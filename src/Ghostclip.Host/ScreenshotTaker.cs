using System.Diagnostics;
using Ghostclip.Core;
using Serilog;

namespace Ghostclip.Host;

/// <summary>
/// The screenshot hotkey: one frame of the recorded monitor, saved as
/// &lt;Game&gt;\&lt;Game&gt;_YYYY-MM-DD_HH-MM-SS.jpg next to the clips, so the library
/// lists it with them. About half a second, and nothing touches the game.
/// </summary>
internal sealed class ScreenshotTaker(Func<GhostclipConfig> config, ILogger log)
{
    // One at a time: two presses in the same second would otherwise pick the same name and write one file.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<string> TakeAsync(string game, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await TakeOneAsync(game, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saves an already taken picture (a window or an area) next to the other screenshots, as PNG.</summary>
    public string SavePicture(string game, Bitmap picture)
    {
        var output = ClipNaming.BuildPath(config().ResolvedClipsFolder, game, DateTime.Now, File.Exists, ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        // Сначала во временный файл: при полном диске не останется обрезанной картинки.
        try
        {
            picture.Save(PartFile.For(output), System.Drawing.Imaging.ImageFormat.Png);
            PartFile.Commit(output);
        }
        catch
        {
            PartFile.Discard(output);
            throw;
        }
        log.Information("Screenshot saved: {Path}", output);
        return output;
    }

    private async Task<string> TakeOneAsync(string game, CancellationToken ct)
    {
        var cfg = config();
        var ffmpeg = FfmpegLocator.Find(cfg.FfmpegPath, AppContext.BaseDirectory)
            ?? throw new InvalidOperationException(L("FFmpeg was not found.", "O FFmpeg não foi encontrado.", "No se encontró FFmpeg.", "FFmpeg не найден."));
        var output = ClipNaming.BuildPath(cfg.ResolvedClipsFolder, game, DateTime.Now, File.Exists, ".jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        // Normal priority: the moment is now, and it's one frame.
        var r = await ProcessRunner.RunAsync(ffmpeg, FfmpegArgs.Screenshot(cfg.Monitor, PartFile.For(output)),
            TimeSpan.FromSeconds(10), ProcessPriorityClass.Normal, ct).ConfigureAwait(false);
        if (!r.Succeeded || !File.Exists(PartFile.For(output)))
        {
            PartFile.Discard(output);
            throw new InvalidOperationException(L($"Could not take the screenshot: {(r.TimedOut ? "timed out" : r.FirstError)}",
                $"Não foi possível tirar o print: {(r.TimedOut ? "tempo esgotado" : r.FirstError)}", $"No se pudo hacer la captura: {(r.TimedOut ? "tiempo agotado" : r.FirstError)}", $"Не удалось сделать снимок экрана. {r.RussianError}"));
        }
        PartFile.Commit(output);
        log.Information("Screenshot saved: {Path} ({Ms} ms)", output, (long)r.Elapsed.TotalMilliseconds);
        return output;
    }
}
