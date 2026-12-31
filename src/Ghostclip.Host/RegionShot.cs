using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Ghostclip.Host;

/// <summary>
/// Скриншот окна или области: экран "замораживается" картинкой, по ней
/// можно щёлкнуть по окну или выделить прямоугольник мышкой.
/// Esc или правая кнопка - отмена.
/// </summary>
internal sealed class RegionShot : Form
{
    private const int DragStart = 6;

    private readonly Bitmap _frozen;
    private readonly Bitmap _dimmed;
    private readonly List<Rectangle> _windows;
    private Point _pressed;
    private Rectangle _selection;
    private bool _mouseDown;
    private bool _dragging;

    private RegionShot(Rectangle desktop, Bitmap frozen, List<Rectangle> windows)
    {
        _frozen = frozen;
        _windows = windows;
        _dimmed = new Bitmap(frozen);
        using (var g = Graphics.FromImage(_dimmed))
        using (var shade = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
        {
            g.FillRectangle(shade, 0, 0, _dimmed.Width, _dimmed.Height);
        }

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        Bounds = desktop;
    }

    /// <summary>Выбранный кусок экрана или null, если отменили.</summary>
    public Bitmap? Result { get; private set; }

    private static bool _open;

    /// <summary>Показывает выбор и вызывает <paramref name="done"/> с картинкой или null.</summary>
    public static void Start(Action<Bitmap?> done)
    {
        if (_open) return;
        var desktop = SystemInformation.VirtualScreen;
        var frozen = new Bitmap(desktop.Width, desktop.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(frozen);
            g.CopyFromScreen(desktop.Location, Point.Empty, desktop.Size);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Заблокированный экран или окно подтверждения прав: снимать нечего.
            frozen.Dispose();
            done(null);
            return;
        }
        var form = new RegionShot(desktop, frozen, VisibleWindows(desktop));
        _open = true;
        form.FormClosed += (_, _) =>
        {
            _open = false;
            var result = form.Result;
            form.Dispose();
            done(result);
        };
        try
        {
            form.Show();
            // При разном масштабе мониторов Windows могла изменить размер окна при показе.
            form.Bounds = desktop;
            form.Activate();
            SetForegroundWindow(form.Handle);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _open = false;
            form.Dispose();
            done(null);
        }
    }

    // Затемнение и рамка выбора видны только человеку: в идущую запись они не попадают.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Close();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right)
        {
            Close();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        _mouseDown = true;
        _pressed = e.Location;
        _dragging = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_mouseDown && (Math.Abs(e.X - _pressed.X) > DragStart || Math.Abs(e.Y - _pressed.Y) > DragStart)) _dragging = true;
        var next = _dragging
            ? Rectangle.FromLTRB(Math.Min(e.X, _pressed.X), Math.Min(e.Y, _pressed.Y), Math.Max(e.X, _pressed.X), Math.Max(e.Y, _pressed.Y))
            : WindowAt(e.Location);
        if (next == _selection) return;
        _selection = next;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !_mouseDown) return;
        _mouseDown = false;
        // Считаем по точке, где кнопку отпустили, а не по последнему движению мыши.
        var chosen = _dragging
            ? Rectangle.FromLTRB(Math.Min(e.X, _pressed.X), Math.Min(e.Y, _pressed.Y), Math.Max(e.X, _pressed.X), Math.Max(e.Y, _pressed.Y))
            : WindowAt(e.Location);
        chosen.Intersect(new Rectangle(Point.Empty, _frozen.Size));
        if (chosen.Width > 1 && chosen.Height > 1) Result = _frozen.Clone(chosen, _frozen.PixelFormat);
        Close();
    }

    // Верхнее окно под мышкой; если окна нет - весь монитор под мышкой.
    private Rectangle WindowAt(Point point)
    {
        foreach (var window in _windows)
        {
            if (window.Contains(point)) return window;
        }
        var screen = Screen.FromPoint(new Point(point.X + Left, point.Y + Top)).Bounds;
        screen.Offset(-Left, -Top);
        return screen;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.DrawImageUnscaled(_dimmed, 0, 0);
        if (_selection.Width <= 0 || _selection.Height <= 0) return;
        g.DrawImage(_frozen, _selection, _selection, GraphicsUnit.Pixel);
        using var pen = new Pen(Color.FromArgb(10, 132, 255), 2);
        g.DrawRectangle(pen, _selection);
        var size = $"{_selection.Width} × {_selection.Height}";
        using var font = new Font("Segoe UI", 10f, FontStyle.Bold);
        var textSize = TextRenderer.MeasureText(size, font);
        var at = new Point(_selection.Left, _selection.Top - textSize.Height - 4);
        if (at.Y < 0) at = new Point(_selection.Left + 6, _selection.Top + 6);
        TextRenderer.DrawText(g, size, font, at, Color.White, Color.FromArgb(28, 28, 30));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _frozen.Dispose();
            _dimmed.Dispose();
        }
        base.Dispose(disposing);
    }

    // Список видимых окон сверху вниз, в координатах картинки. Берётся до показа своего окна.
    private static List<Rectangle> VisibleWindows(Rectangle desktop)
    {
        var windows = new List<Rectangle>();
        var own = (uint)Environment.ProcessId;
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || IsIconic(window)) return true;
            GetWindowThreadProcessId(window, out var process);
            if (process == own) return true;
            // "Скрытые" (cloaked) окна: свёрнутые приложения из Store, окна с других рабочих столов.
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            // Прозрачные для мышки окна - это чужие оверлеи, выбирать их незачем.
            if ((GetWindowLong(window, -20) & 0x20) != 0) return true;
            // Настоящие границы окна, без невидимых полей для тени.
            if (DwmGetWindowAttribute(window, 9, out Rect r, Marshal.SizeOf<Rect>()) != 0) return true;
            var bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            bounds.Intersect(desktop);
            if (bounds.Width < 40 || bounds.Height < 40) return true;
            bounds.Offset(-desktop.Left, -desktop.Top);
            windows.Add(bounds);
            return true;
        }, 0);
        return windows;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumWindowsCallback(nint window, nint parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int size);
}
