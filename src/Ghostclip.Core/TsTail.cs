namespace Ghostclip.Core;

/// <summary>
/// Кусок буфера, который FFmpeg ещё пишет, копируется на полуслове: последний кадр
/// в нём может быть неполным и в ролике выглядит как битый квадрат в самом конце.
/// Здесь копия обрезается перед началом последнего кадра (файл MPEG-TS состоит из
/// пакетов по 188 байт, начало кадра помечено в заголовке пакета).
/// </summary>
public static class TsTail
{
    private const int Packet = 188;

    /// <summary>Сколько байт оставить. Всё целиком, если начало видеокадра не найдено.</summary>
    public static int CompleteLength(ReadOnlySpan<byte> data)
    {
        for (var at = (data.Length / Packet - 1) * Packet; at >= 0; at -= Packet)
        {
            if (StartsVideoFrame(data.Slice(at, Packet))) return at;
        }
        return data.Length;
    }

    /// <returns>false - целого кадра в файле нет вовсе, такой кусок склеивать не нужно.</returns>
    public static bool CutUnfinishedFrame(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var data = new byte[file.Length];
        file.ReadExactly(data);
        var keep = CompleteLength(data);
        if (keep == data.Length) return true;
        // Кадр был один-единственный: после обрезки остались бы только служебные таблицы.
        if (CompleteLength(data.AsSpan(0, keep)) == keep) return false;
        file.SetLength(keep);
        return true;
    }

    private static bool StartsVideoFrame(ReadOnlySpan<byte> p)
    {
        // 0x47 - начало пакета, 0x40 во втором байте - "здесь начинается новый блок данных".
        if (p[0] != 0x47 || (p[1] & 0x40) == 0 || (p[3] & 0x10) == 0) return false;
        var payload = (p[3] & 0x20) == 0 ? 4 : 5 + p[4];
        // 00 00 01 Ex - заголовок видеопотока (у звука другие номера).
        return payload + 4 <= p.Length && p[payload] == 0 && p[payload + 1] == 0 && p[payload + 2] == 1 && (p[payload + 3] & 0xF0) == 0xE0;
    }
}
