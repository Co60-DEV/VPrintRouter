using System.Drawing.Drawing2D;

namespace VPrintRouterSetup;

/// <summary>Flat rounded button drawn by hand so the installer does not depend on visual styles.</summary>
internal sealed class RoundedButton : Button
{
    private bool _hover;
    private bool _pressed;

    public int CornerRadius { get; set; } = 9;
    public Color FillColor { get; set; } = Color.FromArgb(79, 70, 229);
    public Color HoverColor { get; set; } = Color.FromArgb(99, 102, 241);
    public Color PressedColor { get; set; } = Color.FromArgb(67, 56, 202);
    public Color TextColor { get; set; } = Color.White;
    public Color BorderColor { get; set; } = Color.Transparent;
    public float BorderWidth { get; set; }
    public Color DisabledFillColor { get; set; } = Color.FromArgb(203, 213, 225);
    public Color DisabledTextColor { get; set; } = Color.White;

    public RoundedButton()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        TabStop = true;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }
        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var background = new SolidBrush(Parent?.BackColor ?? Color.White))
        {
            g.FillRectangle(background, ClientRectangle);
        }

        var fill = !Enabled ? DisabledFillColor : (_pressed ? PressedColor : (_hover ? HoverColor : FillColor));
        var textColor = !Enabled ? DisabledTextColor : TextColor;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = RoundedRect(rect, CornerRadius);
        using (var brush = new SolidBrush(fill))
        {
            g.FillPath(brush, path);
        }
        if (BorderWidth > 0 && BorderColor != Color.Transparent)
        {
            using var pen = new Pen(BorderColor, BorderWidth) { Alignment = PenAlignment.Inset };
            g.DrawPath(pen, path);
        }
        if (Focused && ShowFocusCues)
        {
            var focusRect = Rectangle.Inflate(rect, -4, -4);
            using var focusPath = RoundedRect(focusRect, Math.Max(2, CornerRadius - 3));
            using var focusPen = new Pen(Color.FromArgb(150, textColor), 1f) { DashStyle = DashStyle.Dot };
            g.DrawPath(focusPen, focusPath);
        }

        TextRenderer.DrawText(
            g, Text, Font, ClientRectangle, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    internal static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        var d = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>Rounded progress bar painted in the installer accent colour.</summary>
internal sealed class AccentProgressBar : Control
{
    private int _value;

    public int Value
    {
        get => _value;
        set
        {
            _value = Math.Clamp(value, 0, 100);
            Invalidate();
        }
    }

    public Color TrackColor { get; set; } = Color.FromArgb(226, 232, 240);
    public Color BarColor { get; set; } = Color.FromArgb(79, 70, 229);

    public AccentProgressBar()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw, true);
        Height = 12;
        TabStop = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Color.White);

        var h = Math.Min(Height, 10);
        var y = (Height - h) / 2;
        var track = new Rectangle(0, y, Math.Max(1, Width - 1), h - 1);
        using (var trackPath = RoundedButton.RoundedRect(track, h / 2))
        using (var trackBrush = new SolidBrush(TrackColor))
        {
            g.FillPath(trackBrush, trackPath);
        }

        if (_value > 0)
        {
            var width = Math.Max(h, (int)Math.Round((Width - 1) * (_value / 100.0)));
            var fill = new Rectangle(0, y, Math.Min(width, Math.Max(1, Width - 1)), h - 1);
            using var fillPath = RoundedButton.RoundedRect(fill, h / 2);
            using var fillBrush = new SolidBrush(BarColor);
            g.FillPath(fillBrush, fillPath);
        }
    }
}

/// <summary>Panel with a horizontal indigo gradient used as the installer header.</summary>
internal sealed class GradientPanel : Panel
{
    public Color StartColor { get; set; } = Color.FromArgb(67, 56, 202);
    public Color EndColor { get; set; } = Color.FromArgb(99, 102, 241);

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (ClientRectangle.Width <= 0 || ClientRectangle.Height <= 0)
        {
            return;
        }
        using var brush = new LinearGradientBrush(ClientRectangle, StartColor, EndColor, LinearGradientMode.Horizontal);
        e.Graphics.FillRectangle(brush, ClientRectangle);
    }
}

/// <summary>Footer panel with a thin top border line.</summary>
internal sealed class FooterPanel : Panel
{
    public Color LineColor { get; set; } = Color.FromArgb(226, 232, 240);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(LineColor, 1f);
        e.Graphics.DrawLine(pen, 0, 0, Width, 0);
    }
}
