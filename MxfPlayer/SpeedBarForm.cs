namespace MxfPlayer;

internal sealed class SpeedBarForm : Form
{
    private readonly Action<int> _apply;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private bool _dragging;
    private int _rate;
    private int _applied;
    private int MarginX => ClientSize.Width / 12;
    private int TrackWidth => ClientSize.Width - 2 * MarginX;

    public SpeedBarForm(Action<int> apply)
    {
        _apply = apply;
        Text = "Speed Bar";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(32, 35, 68);
        ForeColor = Color.LightBlue;
        ClientSize = new Size(384, 86);
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (_dragging && _rate != _applied)
                ApplyRate();
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        int y = ClientSize.Height / 2;
        using var track = new Pen(Color.WhiteSmoke, 3);
        using var tick = new Pen(ForeColor, 2);
        g.DrawLine(track, MarginX, y, MarginX + TrackWidth, y);
        void LabelAt(string text, int x, int top, Color color)
        {
            var size = TextRenderer.MeasureText(g, text, Font);
            TextRenderer.DrawText(g, text, Font, new Point(x - size.Width / 2, top), color);
        }
        for (int i = -16; i <= 16; i += 4)
        {
            int x = MarginX + (i + 16) * TrackWidth / 32;
            int h = i % 8 == 0 ? 14 : 8;
            g.DrawLine(tick, x, y - h, x, y + h);
            if (i % 8 == 0)
                LabelAt(i.ToString("+0;-0;0"), x, 5, ForeColor);
        }
        int thumb = MarginX + (_rate + 16) * TrackWidth / 32;
        g.FillRectangle(Brushes.WhiteSmoke, thumb - 6, y - 11, 12, 22);
        g.DrawLine(Pens.Gray, thumb - 4, y, thumb + 4, y);
        LabelAt($"{_rate}x", thumb, y + 16, Color.White);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || Math.Abs(e.Y - ClientSize.Height / 2) > 16)
            return;
        _dragging = true;
        Capture = true;
        SetPosition(e.X, true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) SetPosition(e.X, false);
    }

    private void SetPosition(int x, bool initial)
    {
        int rate = Math.Clamp((int)Math.Round((x - MarginX) * 32d / TrackWidth - 16), -16, 16);
        if (!initial && rate == _rate) return;
        _rate = rate;
        Invalidate();
        if (initial || rate == 0 || !_timer.Enabled)
            ApplyRate();
    }

    private void ApplyRate()
    {
        _timer.Stop();
        _applied = _rate;
        if (_rate != 0) _timer.Start();
        _apply(_rate);
    }

    private void ReleaseThumb()
    {
        if (!_dragging) return;
        _dragging = false;
        _timer.Stop();
        Capture = false;
        _rate = _applied = 0;
        Invalidate();
        _apply(0);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) ReleaseThumb();
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) ReleaseThumb();
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        if (!Enabled) ReleaseThumb();
        base.OnEnabledChanged(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        ReleaseThumb();
        base.OnDeactivate(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        ReleaseThumb();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
