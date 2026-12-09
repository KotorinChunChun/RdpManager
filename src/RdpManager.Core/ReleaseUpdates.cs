using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RdpManager.Core;

/// <summary>Which GitHub releases a build follows: stable builds use ordinary releases, development builds use pre-releases.</summary>
public enum ReleaseChannel
{
    Stable,
    Development
}

public sealed record ReleaseAsset(string Name, Uri Url, long Size);

public sealed record AvailableUpdate(Version Version, string VersionText, string Tag, string Title, Uri Page,
    DateTimeOffset? Published, ReleaseAsset Setup, ReleaseAsset Checksums, ReleaseAsset Packages);

/// <summary>
/// Finds and downloads RdpManager setups published on GitHub Releases. Only this repository's release assets are
/// accepted, and the setup must match both the release's SHA256SUMS and its package ledger before it is kept.
/// </summary>
public sealed partial class ReleaseUpdateClient : IDisposable
{
    public const string Repository = "KotorinChunChun/RdpManager";
    public const string AppId = "KotorinToys.RdpManager";
    public static readonly Uri ReleasesApi = new($"https://api.github.com/repos/{Repository}/releases?per_page=30");
    private const string DownloadPrefix = $"https://github.com/{Repository}/releases/download/";
    private const string PagePrefix = $"https://github.com/{Repository}/releases/tag/";
    private const string ChecksumsName = "SHA256SUMS";
    private const string PackagesName = "RdpManager-packages.json";
    public const long MaximumSetupBytes = 256L * 1024 * 1024;
    private const int MaximumMetadataBytes = 64 * 1024;
    private const int MaximumListBytes = 4 * 1024 * 1024;

    private readonly HttpClient _http;

    public ReleaseUpdateClient(Version current, HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(10);
        // No user or machine details: only the product and its version, which GitHub requires as a User-Agent.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RdpManager", Normalize(current).ToString()));
    }

    public void Dispose() => _http.Dispose();

    public async Task<AvailableUpdate?> CheckAsync(Version current, ReleaseChannel channel, CancellationToken cancel = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        byte[] body = await ReadLimitedAsync(request, MaximumListBytes, cancel);
        return FindUpdate(Utf8(body), current, channel);
    }

    /// <summary>Downloads the setup into <paramref name="directory"/> and returns its path once both checksums agree.</summary>
    public async Task<string> DownloadAsync(AvailableUpdate update, string directory, IProgress<long>? progress = null,
        CancellationToken cancel = default)
    {
        string sums = Utf8(await ReadLimitedAsync(Get(update.Checksums.Url), MaximumMetadataBytes, cancel));
        string packages = Utf8(await ReadLimitedAsync(Get(update.Packages.Url), MaximumMetadataBytes, cancel));
        string expected = ExpectedHash(sums, packages, update);

        string path = Path.Combine(directory, update.Setup.Name);
        try
        {
            using var request = Get(update.Setup.Url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Setup.Size)
                throw new InvalidDataException("セットアップの大きさが公開情報と一致しません。");
            await using var source = await response.Content.ReadAsStreamAsync(cancel);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel)) > 0)
            {
                total += read;
                if (total > update.Setup.Size)
                    throw new InvalidDataException("セットアップの大きさが公開情報を超えました。");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                progress?.Report(total);
            }
            if (total != update.Setup.Size)
                throw new InvalidDataException("セットアップを最後まで受信できませんでした。");
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expected, StringComparison.Ordinal))
                throw new InvalidDataException("セットアップの SHA-256 が公開されたチェックサムと一致しません。");
        }
        catch
        {
            TryDelete(path);
            throw;
        }
        return path;
    }

    /// <summary>Selects the newest complete release above <paramref name="current"/> on the given channel.</summary>
    public static AvailableUpdate? FindUpdate(string releasesJson, Version current, ReleaseChannel channel)
    {
        Version installed = Normalize(current);
        AvailableUpdate? best = null;
        try
        {
            using var document = JsonDocument.Parse(releasesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("GitHub のリリース一覧の形式が想定と異なります。");
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (TryRead(release, channel) is not { } candidate || candidate.Version <= installed)
                    continue;
                if (best is null || candidate.Version > best.Version)
                    best = candidate;
            }
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("GitHub のリリース一覧を読み取れません。", error);
        }
        return best;
    }

    /// <summary>Returns the lower-case SHA-256 that both SHA256SUMS and the package ledger agree on.</summary>
    public static string ExpectedHash(string sums, string packages, AvailableUpdate update)
    {
        string? listed = null;
        foreach (string line in sums.Split('\n'))
        {
            var match = ChecksumLine().Match(line.TrimEnd('\r'));
            if (match.Success && match.Groups["name"].Value == update.Setup.Name)
            {
                if (listed is not null)
                    throw new InvalidDataException("SHA256SUMS にセットアップが重複しています。");
                listed = match.Groups["hash"].Value.ToLowerInvariant();
            }
        }
        if (listed is null)
            throw new InvalidDataException("SHA256SUMS にセットアップの記載がありません。");

        try
        {
            using var document = JsonDocument.Parse(packages);
            var matches = document.RootElement.GetProperty("packages").EnumerateArray()
                .Where(package => Text(package, "file") == update.Setup.Name).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException("配布台帳にセットアップが1件だけ記載されていません。");
            var entry = matches[0];
            if (Text(entry, "appId") != AppId || Text(entry, "version") != update.VersionText)
                throw new InvalidDataException("配布台帳の製品または版が更新先と一致しません。");
            if (!string.Equals(Text(entry, "sha256"), listed, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("配布台帳と SHA256SUMS のチェックサムが一致しません。");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("配布台帳を読み取れません。", error);
        }
        return listed;
    }

    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static AvailableUpdate? TryRead(JsonElement release, ReleaseChannel channel)
    {
        if (release.ValueKind != JsonValueKind.Object || Flag(release, "draft") ||
            Flag(release, "prerelease") != (channel == ReleaseChannel.Development))
            return null;
        string? tag = Text(release, "tag_name");
        var tagMatch = tag is null ? Match.Empty : TagPattern().Match(tag);
        if (!tagMatch.Success || !Version.TryParse(tagMatch.Groups[1].Value, out var parsed) ||
            Text(release, "html_url") is not string page || page != PagePrefix + tag)
            return null;
        string versionText = tagMatch.Groups[1].Value;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        var setup = Asset(assets, tag!, $"RdpManager-{versionText}-setup.exe", MaximumSetupBytes);
        var sums = Asset(assets, tag!, ChecksumsName, MaximumMetadataBytes);
        var packages = Asset(assets, tag!, PackagesName, MaximumMetadataBytes);
        if (setup is null || sums is null || packages is null)
            return null;
        DateTimeOffset? published = DateTimeOffset.TryParse(Text(release, "published_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date) ? date : null;
        string title = Text(release, "name") is { Length: > 0 } name ? name : tag!;
        return new AvailableUpdate(Normalize(parsed), versionText, tag!, title, new Uri(page), published, setup, sums, packages);
    }

    private static ReleaseAsset? Asset(JsonElement assets, string tag, string name, long limit)
    {
        var matches = assets.EnumerateArray().Where(asset => asset.ValueKind == JsonValueKind.Object && Text(asset, "name") == name).ToArray();
        if (matches.Length != 1)
            return null;
        var asset = matches[0];
        if (Text(asset, "state") is string state && state != "uploaded")
            return null;
        if (Text(asset, "browser_download_url") is not string url || url != DownloadPrefix + tag + "/" + name ||
            !asset.TryGetProperty("size", out var sizeValue) || !sizeValue.TryGetInt64(out long size) || size <= 0 || size > limit)
            return null;
        return new ReleaseAsset(name, new Uri(url), size);
    }

    private async Task<byte[]> ReadLimitedAsync(HttpRequestMessage request, int limit, CancellationToken cancel)
    {
        using (request)
        using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > limit)
                throw new InvalidDataException("更新情報が大きすぎます。");
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
            {
                if (buffer.Length + read > limit)
                    throw new InvalidDataException("更新情報が大きすぎます。");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }

    private static HttpRequestMessage Get(Uri url) => new(HttpMethod.Get, url);

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^v(\d{1,5}\.\d{1,5}\.\d{1,5}(?:\.\d{1,5})?)$")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{64}) [ *](?<name>[^\s/\\]+)$")]
    private static partial Regex ChecksumLine();
}
