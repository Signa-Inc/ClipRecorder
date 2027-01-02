using System.Security.Cryptography;
using System.Text.Json;

namespace Ghostclip.Core;

public sealed record AppUpdate(string Version, Uri Address, long Size, string Digest);

public sealed class UpdateClient : IDisposable
{
    public const string RepositoryUrl = "https://github.com/Signa-Inc/ClipRecorder";
    private const string Latest = "https://api.github.com/repos/Signa-Inc/ClipRecorder/releases/latest";
    private const string Setup = "ClipRecorder_Setup.exe";
    private readonly Uri? _feed;
    private readonly HttpClient _client;

    public UpdateClient(string? testFeed, HttpMessageHandler? handler = null)
    {
        if (testFeed is null) _feed = new Uri(Latest);
        // Uri принимает и сокращённые адреса вроде 127.1. Требуем буквальный адрес с портом.
        else if (Uri.TryCreate(testFeed, UriKind.Absolute, out var url) && url.Port > 0 &&
            testFeed.StartsWith($"http://127.0.0.1:{url.Port}/", StringComparison.Ordinal) &&
            url.Host == "127.0.0.1" && url.IsWellFormedOriginalString()) _feed = url;

        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = testFeed is null,
        }) { MaxResponseContentBufferSize = 1024 * 1024 };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("ClipRecorder");
    }

    public void Dispose() => _client.Dispose();

    private bool Allowed(Uri url, string version, bool redirect)
    {
        if (_feed is null || !url.IsAbsoluteUri || url.UserInfo.Length != 0) return false;
        if (_feed.Scheme == "http")
            return url.Scheme == "http" && url.Host == _feed.Host && url.Port == _feed.Port;
        if (url.Scheme != "https" || !url.IsDefaultPort) return false;
        if (redirect && url.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
            or "github-releases.githubusercontent.com") return true;
        return url == new Uri($"{RepositoryUrl}/releases/download/v{version}/{Setup}");
    }

    public async Task<AppUpdate?> CheckAsync(Version current, CancellationToken stop)
    {
        if (_feed is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        // Метаданные принимаем только от самого API, без перенаправлений.
        using var response = await _client.GetAsync(_feed, timeout.Token).ConfigureAwait(false);
        // Отказ сервера это не "новее ничего нет": кнопка проверки должна сказать, что проверить не вышло.
        if ((int)response.StatusCode >= 400) response.EnsureSuccessStatusCode();
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (Text(root, "tag_name") is not { } tag || !tag.StartsWith('v') ||
                !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
                tag != $"v{version}" || version <= current ||
                !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

            foreach (var asset in assets.EnumerateArray())
            {
                if (Text(asset, "name") != Setup || !asset.TryGetProperty("size", out var size) ||
                    size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length) || length <= 0 ||
                    Text(asset, "digest") is not { Length: 71 } digest ||
                    !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || !digest[7..].All(Uri.IsHexDigit) ||
                    !Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url) ||
                    !Allowed(url, version.ToString(), false)) continue;
                return new AppUpdate(version.ToString(), url, length, digest[7..]);
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async Task<FileStream> DownloadAsync(AppUpdate update, string path, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var url = update.Address;
        for (int hop = 0; hop <= 5 && Allowed(url, update.Version, hop > 0); hop++)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                url = new Uri(url, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Size) throw new InvalidDataException();
            using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[128 * 1024];
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (count > update.Size - output.Position) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                }
            }

            // Сверяем файл на диске и держим его открытым без права замены до запуска.
            var file = File.OpenRead(path);
            try
            {
                if (file.Length != update.Size) throw new InvalidDataException();
                var hash = await SHA256.HashDataAsync(file, stop).ConfigureAwait(false);
                if (!Convert.ToHexString(hash).Equals(update.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
                return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        throw new InvalidDataException();
    }
}
