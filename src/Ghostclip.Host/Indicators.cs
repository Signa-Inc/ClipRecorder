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

/// <summary>
/// Значок справа снизу: маленький квадрат с рисунком без подписи (стрелка по кругу - повтор
/// включён, красный кружок - идёт запись). Для коротких сообщений растягивается под текст.
/// </summary>
internal sealed class Badge : HiddenFromCaptureWindow
{
    private const int IconSide = 36;
    private string? _message;
    private bool _record;
    private readonly Font _font = new("Segoe UI", 10f, FontStyle.Bold);

    public Badge()
    {
        BackColor = Color.FromArgb(28, 28, 30);
        Opacity = 0.85;
    }

    /// <summary>Значок повтора, а во время записи рядом ещё и значок записи.</summary>
    public void ShowIcons(Rectangle workArea, float scale, bool record)
    {
        _message = null;
        _record = record;
        var side = (int)(IconSide * scale);
        Place(workArea, scale, record ? side * 2 : side, side);
    }

    /// <summary>Короткое сообщение с синей точкой.</summary>
    public void ShowMessage(Rectangle workArea, float scale, string message)
    {
        _message = message;
        var textWidth = TextRenderer.MeasureText(message, _font, Size.Empty, TextFormatFlags.NoPadding).Width;
        // MeasureText считает в DPI главного экрана, поэтому берём запас под масштаб.
        Place(workArea, scale, (int)(textWidth + 48 * scale), (int)(IconSide * scale));
    }

    private void Place(Rectangle workArea, float scale, int width, int height)
    {
        var margin = (int)(14 * scale);
        ShowAt(new Rectangle(workArea.Right - width - margin, workArea.Bottom - height - margin, width, height));
        using var path = Rounded(new Rectangle(0, 0, width, height), Math.Max(3, height / 5));
        Region = new Region(path);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_message is not null)
        {
            var dot = Height / 3;
            using var blue = new SolidBrush(Color.FromArgb(10, 132, 255));
            g.FillEllipse(blue, dot, (Height - dot) / 2, dot, dot);
            var area = new Rectangle(dot * 2 + Height / 5, 0, Width, Height);
            TextRenderer.DrawText(g, _message, _font, area, Color.White, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            return;
        }
        DrawReplay(g, new PointF(Height / 2f, Height / 2f), Height);
        if (_record) DrawRecord(g, new PointF(Height * 1.5f, Height / 2f), Height);
    }

    // Стрелка по кругу с треугольником "играть" внутри.
    private static void DrawReplay(Graphics g, PointF c, float side)
    {
        var r = side * 0.29f;
        using var pen = new Pen(Color.FromArgb(118, 222, 110), side * 0.085f);
        using var brush = new SolidBrush(pen.Color);
        // Дуга идёт по часовой стрелке и кончается сверху, там же остриё стрелки.
        g.DrawArc(pen, c.X - r, c.Y - r, r * 2, r * 2, -25, 295);
        var head = side * 0.15f;
        g.FillPolygon(brush, [new PointF(c.X + head, c.Y - r), new PointF(c.X - head * 0.35f, c.Y - r - head * 0.85f), new PointF(c.X - head * 0.35f, c.Y - r + head * 0.85f)]);
        var play = side * 0.11f;
        g.FillPolygon(Brushes.White, [new PointF(c.X - play * 0.7f, c.Y - play), new PointF(c.X + play, c.Y), new PointF(c.X - play * 0.7f, c.Y + play)]);
    }

    // Белое кольцо с красным кружком.
    private static void DrawRecord(Graphics g, PointF c, float side)
    {
        var ring = side * 0.3f;
        var dot = side * 0.19f;
        using var pen = new Pen(Color.White, side * 0.065f);
        using var red = new SolidBrush(Color.FromArgb(255, 59, 48));
        g.DrawEllipse(pen, c.X - ring, c.Y - ring, ring * 2, ring * 2);
        g.FillEllipse(red, c.X - dot, c.Y - dot, dot * 2, dot * 2);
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
/// идёт запись - красная рамка и два значка (повтор и запись);
/// работает только повтор - один маленький значок;
/// скриншот - короткая белая вспышка рамки;
/// короткое сообщение ("Повтор сохранён") - пару секунд вместо значка.
/// </summary>
internal sealed class Indicators : IDisposable
{
    private static readonly Color Red = Color.FromArgb(255, 59, 48);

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
    public void Update(string? deviceName, bool showBadge, bool showBorder, bool buffering, bool recording)
    {
        _screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == deviceName) ?? Screen.PrimaryScreen!;
        (_showBadge, _showBorder, _buffering, _recording) = (showBadge, showBorder, buffering, recording);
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
        else if (_notice is not null) _badge.ShowMessage(_screen.WorkingArea, Scale(), _notice);
        else if (_recording || _buffering) _badge.ShowIcons(_screen.WorkingArea, Scale(), _recording);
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
