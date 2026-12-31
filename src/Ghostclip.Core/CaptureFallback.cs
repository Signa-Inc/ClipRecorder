namespace Ghostclip.Core;

/// <summary>
/// Когда запись раз за разом не запускается или падает, пробуем другим способом:
/// сначала иначе передаём кадр в кодировщик видеокарты, потом иначе снимаем экран.
/// Все варианты пишут то же самое видео, отличается только дорога кадра.
/// </summary>
public static class CaptureFallback
{
    public const int Count = 5;

    /// <summary>Настройки для попытки номер <paramref name="attempt"/>; нулевая - как у пользователя.</summary>
    public static GhostclipConfig Apply(GhostclipConfig config, int attempt)
    {
        var other = config.Capture == CaptureMethod.GraphicsCapture ? CaptureMethod.DesktopDuplication : CaptureMethod.GraphicsCapture;
        return (attempt % Count) switch
        {
            1 => config with { Input = EncoderInput.Nv12 },
            2 => config with { Input = EncoderInput.Memory },
            3 => config with { Capture = other, Input = EncoderInput.Auto },
            4 => config with { Capture = other, Input = EncoderInput.Memory },
            _ => config,
        };
    }
}
