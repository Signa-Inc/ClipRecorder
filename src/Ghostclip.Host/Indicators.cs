using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Ghostclip.Host;

/// <summary>
/// Окно, которое видит человек, но не видит запись и скриншот
/// (SetWindowDisplayAffinity с WDA_EXCLUDEFROMCAPTURE). Клики проходят сквозь него,
/// фокус у игры не отбирается.
/// </summary>
internal class HiddenFromCaptureWindow : Form
{
    private const int WS_EX_TOPMOST = 0x8;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_LAYERED = 0x80000;
    private const int WS_EX_NOACTIVATE = 0x8000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    public HiddenFromCaptureWindow()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
    }

    /// <summary>False, когда Windows не умеет прятать окно от записи: тогда его лучше не показывать.</summary>
    public bool Hidden { get; private set; }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // "Прозрачное для мышки" окно Windows не рисует, пока ему не задали непрозрачность.
        if (Opacity >= 1) SetLayeredWindowAttributes(Handle, 0, 255, 2);
        Hidden = SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    public void ShowAt(Rectangle bounds)
    {
        if (!IsHandleCreated) CreateHandle();
        if (!Hidden) return;
        Bounds = bounds;
        if (!Visible) Show();
        // Размер после Show: маленькие окна Windows иначе может растянуть до минимума.
        Bounds = bounds;
    }
}

/// <summary>Рамка из четырёх тонких полосок по краям экрана.</summary>
internal sealed class ScreenBorder : IDisposable
{
    private readonly HiddenFromCaptureWindow[] _sides = [new(), new(), new(), new()];

    public void Show(Rectangle screen, Color color, int thickness)
    {
        Rectangle[] places =
        [
            new(screen.Left, screen.Top, screen.Width, thickness),
            new(screen.Left, screen.Bottom - thickness, screen.Width, thickness),
            new(screen.Left, screen.Top + thickness, thickness, screen.Height - 2 * thickness),
            new(screen.Right - thickness, screen.Top + thickness, thickness, screen.Height - 2 * thickness),
        ];
        for (var i = 0; i < _sides.Length; i++)
        {
            _sides[i].BackColor = color;
            _sides[i].ShowAt(places[i]);
        }
    }

    public void Hide()
    {
        foreach (var side in _sides) side.Hide();
    }

    public void Dispose()
    {
        foreach (var side in _sides) side.Dispose();
    }
}

/// <summary>Значок справа снизу: цветная точка и короткая подпись.</summary>
internal sealed class Badge : HiddenFromCaptureWindow
{
    private string _text = "";
    private Color _dot;
    private readonly Font _font = new("Segoe UI", 10f, FontStyle.Bold);

    public Badge()
    {
        BackColor = Color.FromArgb(28, 28, 30);
        Opacity = 0.9;
    }

    public void Show(Rectangle workArea, float scale, string text, Color dot)
    {
        _text = text;
        _dot = dot;
        var textWidth = TextRenderer.MeasureText(text, _font, Size.Empty, TextFormatFlags.NoPadding).Width;
        // MeasureText считает в DPI главного экрана, поэтому берём запас под масштаб.
        var height = (int)(34 * scale);
        var width = (int)(textWidth + 48 * scale);
        var margin = (int)(14 * scale);
        ShowAt(new Rectangle(workArea.Right - width - margin, workArea.Bottom - height - margin, width, height));
        using var path = Rounded(new Rectangle(0, 0, width, height), height / 2);
        Region = new Region(path);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var dotSize = Height / 3;
        using var brush = new SolidBrush(_dot);
        g.FillEllipse(brush, Height / 3, (Height - dotSize) / 2, dotSize, dotSize);
        var area = new Rectangle(Height / 3 + dotSize + Height / 5, 0, Width, Height);
        TextRenderer.DrawText(g, _text, _font, area, Color.White, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _font.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Что сейчас показывать на экране:
/// идёт запись - красная рамка и значок со временем;
/// работает только повтор - маленький значок с зелёной точкой;
/// скриншот - короткая белая вспышка рамки;
/// короткое сообщение ("Повтор сохранён") - пару секунд вместо значка.
/// </summary>
internal sealed class Indicators : IDisposable
{
    private static readonly Color Red = Color.FromArgb(255, 59, 48);
    private static readonly Color Green = Color.FromArgb(52, 199, 89);
    private static readonly Color Blue = Color.FromArgb(10, 132, 255);

    private readonly ScreenBorder _recordBorder = new();
    private readonly ScreenBorder _flashBorder = new();
    private readonly Badge _badge = new();
    private readonly System.Windows.Forms.Timer _flashTimer = new() { Interval = 300 };
    private readonly System.Windows.Forms.Timer _noticeTimer = new() { Interval = 2500 };
    private readonly Stopwatch _clock = new();

    private Screen _screen = Screen.PrimaryScreen!;
    private bool _showBadge;
    private bool _showBorder;
    private bool _buffering;
    private bool _recording;
    private string _recordingText = "";
    private string _bufferText = "";
    private string? _notice;

    public Indicators()
    {
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            _flashBorder.Hide();
        };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            _notice = null;
            Draw();
        };
    }

    /// <param name="deviceName">Имя записываемого монитора (\\.\DISPLAY1), null - главный.</param>
    public void Update(string? deviceName, bool showBadge, bool showBorder, bool buffering, bool recording,
        string recordingText, string bufferText)
    {
        _screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == deviceName) ?? Screen.PrimaryScreen!;
        (_showBadge, _showBorder, _buffering, _recording) = (showBadge, showBorder, buffering, recording);
        (_recordingText, _bufferText) = (recordingText, bufferText);
        Draw();
    }

    public void Flash()
    {
        if (!_showBorder) return;
        _flashBorder.Show(_screen.Bounds, Color.White, Thickness() * 2);
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    public void Notice(string text)
    {
        _notice = text;
        _noticeTimer.Stop();
        _noticeTimer.Start();
        Draw();
    }

    private float Scale()
    {
        using var g = Graphics.FromHwnd(_badge.Handle);
        return g.DpiX / 96f;
    }

    private int Thickness() => Math.Max(3, (int)(4 * Scale()));

    private void Draw()
    {
        if (_recording && _showBorder) _recordBorder.Show(_screen.Bounds, Red, Thickness());
        else _recordBorder.Hide();

        if (!_showBadge) _badge.Hide();
        else if (_notice is not null) _badge.Show(_screen.WorkingArea, Scale(), _notice, Blue);
        else if (_recording) _badge.Show(_screen.WorkingArea, Scale(), _recordingText, Red);
        else if (_buffering) _badge.Show(_screen.WorkingArea, Scale(), _bufferText, Green);
        else _badge.Hide();
    }

    public void Dispose()
    {
        _flashTimer.Dispose();
        _noticeTimer.Dispose();
        _recordBorder.Dispose();
        _flashBorder.Dispose();
        _badge.Dispose();
    }
}
