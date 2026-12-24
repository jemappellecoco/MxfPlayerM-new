using System.Runtime.InteropServices;

namespace MxfPlayer;

internal sealed class FrameTrackBar : TrackBar
{
    private const int TbmGetThumbRect = 0x419, TbmGetChannelRect = 0x41A;
    private const int LeftDown = 0x201, LeftUp = 0x202, LeftDoubleClick = 0x203, MouseMoveMessage = 0x200;
    private int _grabOffset, _startX, _startFrame;
    private bool _grabbedThumb;

    public bool Dragging { get; private set; }
    public event Action<int>? PreviewFrame;
    public event Action<int>? CommitFrame;
    public event Action? DragCanceled;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr GetRect(IntPtr handle, int message, IntPtr wParam, out NativeRect rect);

    private (int First, int Last, NativeRect Thumb) Geometry()
    {
        GetRect(Handle, TbmGetChannelRect, IntPtr.Zero, out var channel);
        GetRect(Handle, TbmGetThumbRect, IntPtr.Zero, out var thumb);
        int width = thumb.Right - thumb.Left;
        int first = channel.Left + width / 2;
        return (first, Math.Max(first + 1, channel.Right - width + width / 2), thumb);
    }

    public int TickX(int index, int intervals)
    {
        var (first, last, _) = Geometry();
        return first + (int)Math.Round((last - first) * (double)index / intervals);
    }

    private void Preview(int x)
    {
        var (first, last, _) = Geometry();
        int center = Math.Clamp(x - _grabOffset, first, last);
        // Several frames can occupy one pixel. Keep the exact frame on a stationary grab.
        Value = _grabbedThumb && x == _startX ? _startFrame :
            (int)Math.Round((center - first) * (double)Maximum / (last - first));
        PreviewFrame?.Invoke(Value);
    }

    protected override void WndProc(ref Message m)
    {
        // Own the drag so native page clicks cannot move the thumb before hit testing.
        int x = unchecked((short)m.LParam.ToInt64());
        switch (m.Msg)
        {
            case LeftDown:
            case LeftDoubleClick:
                if (Maximum <= 0) return;
                Focus();
                var thumb = Geometry().Thumb;
                _grabbedThumb = x >= thumb.Left && x < thumb.Right;
                _grabOffset = _grabbedThumb ? x - (thumb.Left + thumb.Right) / 2 : 0;
                _startX = x;
                _startFrame = Value;
                Dragging = true;
                Capture = true;
                Preview(x);
                return;
            case MouseMoveMessage when Dragging:
                Preview(x);
                return;
            case LeftUp when Dragging:
                Preview(x);
                int frame = Value;
                Dragging = false;
                Capture = false;
                if (_grabbedThumb && x == _startX) DragCanceled?.Invoke();
                else CommitFrame?.Invoke(frame);
                return;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (Dragging && !Capture)
        {
            Dragging = false;
            DragCanceled?.Invoke();
        }
        base.OnMouseCaptureChanged(e);
    }
}
