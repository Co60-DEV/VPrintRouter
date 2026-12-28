using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using VPrintRouter.Models;
using VPrintRouter.Shared;

namespace VPrintRouter.Services;

/// <summary>A GitHub release of VPrint Router that can be installed by the updater.</summary>
public sealed record UpdateRelease(
    string Version,
    string TagName,
    string Name,
    string HtmlUrl,
    string Notes,
    DateTimeOffset? PublishedAt,
    string? SetupDownloadUrl,
    string? ChecksumsDownloadUrl,
    long SetupSize,
    bool CanInstall)
{
    public string PublishedText =>
        PublishedAt.HasValue ? PublishedAt.Value.ToLocalTime().ToString("dd.MM.yyyy") : "—";

    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(Name) ? $"VPrint Router {Version}" : Name.Trim();
}

/// <summary>An installer file that was downloaded and verified, ready to be launched.</summary>
public sealed record PreparedUpdate(
    string Version,
    string SetupPath,
    string Sha256,
    string? PreviousVersion,
    bool IsRollback);

/// <summary>A verified local copy of an installer kept for rolling back.</summary>
public sealed record UpdateBackupInfo(string Version, string SetupPath, string Sha256);

/// <summary>Persisted updater state (not application settings).</summary>
public sealed class UpdateState
{
    /// <summary>Version the current version was updated/rolled back from.</summary>
    public string? PreviousVersion { get; set; }

    /// <summary>Version the user rolled back from; automatic installs skip it (and older ones).</summary>
    public string? SuppressedVersion { get; set; }

    public string? LastCheckedUtc { get; set; }
    public string? LastSeenVersion { get; set; }
    public string? LastNotifiedVersion { get; set; }

    /// <summary>"update" or "rollback" while an installer is running.</summary>
    public string? PendingAction { get; set; }
    public string? PendingFromVersion { get; set; }
    public string? PendingToVersion { get; set; }
}

/// <summary>An update/rollback error with a message already suitable for the UI.</summary>
public sealed class UpdateException : Exception
{
    public int? StatusCode { get; }

    public UpdateException(string message, int? statusCode = null) : base(message)
    {
        StatusCode = statusCode;
    }

    public UpdateException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>GitHub release checks, verified downloads and rollback setup management.
/// Settings live in %APPDATA%\VPrintRouter and are never touched by the updater or the
/// installer; backups and state live in %LOCALAPPDATA%\VPrintRouter\updates.</summary>
public static class UpdateService
{
    public const string GitHubRepo = "Co60-DEV/VPrintRouter";
    public const string RepoUrl = "https://github.com/" + GitHubRepo;
    public const string ReleasesPageUrl = RepoUrl + "/releases";
    public const string ReleasesApiUrl = "https://api.github.com/repos/" + GitHubRepo + "/releases";
    public const string LatestReleaseApiUrl = ReleasesApiUrl + "/latest";
    public const string SetupAssetName = "VPrintRouterSetup.exe";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";
    public const string InstallerArguments = "/S /launch";

    private static readonly Regex VersionRegex = new(
        @"(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HttpClient Client = CreateClient();

    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string UpdateRootDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VPrintRouter", "updates");

    public static string DownloadsDir => Path.Combine(UpdateRootDir, "downloads");

    public static string BackupsDir => Path.Combine(UpdateRootDir, "backups");

    public static string StateFile => Path.Combine(UpdateRootDir, "update-state.json");

    public static string InstalledSetupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VPrintRouter", SetupAssetName);

    private static HttpClient CreateClient()
    {
        // Per-request timeouts are applied explicitly: API calls get 30 seconds and file
        // downloads use a 60-second inactivity timeout that is reset on every read.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", $"VPrintRouter-Updater/{ProductInfo.Version}");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        return client;
    }

    // ------------------------------------------------------------------ versions

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = VersionRegex.Match(text);
        if (!match.Success)
        {
            return null;
        }

        try
        {
            var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minor = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var build = match.Groups[3].Success
                ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
                : 0;
            return new Version(major, minor, build);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    public static string NormalizeVersion(Version? version) =>
        version == null ? string.Empty : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";

    public static string NormalizeVersion(string? text) => NormalizeVersion(ParseVersion(text));

    public static bool IsSameVersion(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        return a != null && b != null && a.CompareTo(b) == 0;
    }

    public static bool IsNewer(string? candidate, string? current)
    {
        var c = ParseVersion(candidate);
        var cur = ParseVersion(current);
        return c != null && cur != null && c.CompareTo(cur) > 0;
    }

    // ------------------------------------------------------------------ GitHub releases

    public static UpdateRelease? ParseRelease(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            GetBool(element, "draft") ||
            GetBool(element, "prerelease"))
        {
            return null;
        }

        var tag = GetString(element, "tag_name")?.Trim();
        var version = ParseVersion(tag);
        if (version == null)
        {
            return null;
        }

        var versionText = NormalizeVersion(version);
        string? setupUrl = null;
        string? checksumsUrl = null;
        long setupSize = 0;

        if (element.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = GetString(asset, "name")?.Trim();
                var url = GetString(asset, "browser_download_url")?.Trim();
                if (string.Equals(name, SetupAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    setupUrl = url;
                    if (asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var sizeValue))
                    {
                        setupSize = sizeValue;
                    }
                }
                else if (string.Equals(name, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = url;
                }
            }
        }

        var htmlUrl = GetString(element, "html_url")?.Trim();
        if (string.IsNullOrEmpty(htmlUrl))
        {
            htmlUrl = $"{ReleasesPageUrl}/tag/{Uri.EscapeDataString(tag ?? versionText)}";
        }

        var releaseName = GetString(element, "name")?.Trim();
        return new UpdateRelease(
            versionText,
            tag ?? versionText,
            string.IsNullOrWhiteSpace(releaseName) ? $"VPrint Router {versionText}" : releaseName,
            htmlUrl,
            GetString(element, "body") ?? string.Empty,
            ParseDate(GetString(element, "published_at")),
            string.IsNullOrEmpty(setupUrl) ? null : setupUrl,
            string.IsNullOrEmpty(checksumsUrl) ? null : checksumsUrl,
            setupSize,
            !string.IsNullOrEmpty(setupUrl) && !string.IsNullOrEmpty(checksumsUrl));
    }

    public static UpdateRelease? ParseLatestRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseRelease(doc.RootElement);
    }

    public static List<UpdateRelease> ParseReleases(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return new List<UpdateRelease>();
        }

        var releases = new List<UpdateRelease>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var release = ParseRelease(item);
            if (release != null)
            {
                releases.Add(release);
            }
        }

        return releases
            .OrderByDescending(release => ParseVersion(release.Version) ?? new Version(0, 0, 0))
            .ToList();
    }

    public static async Task<UpdateRelease> FetchLatestReleaseAsync(CancellationToken ct = default)
    {
        var json = await GetStringAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        UpdateRelease? release;
        try
        {
            release = ParseLatestRelease(json);
        }
        catch (JsonException)
        {
            release = null;
        }
        return release ?? throw new UpdateException("Не удалось разобрать ответ GitHub о последнем выпуске.");
    }

    public static async Task<UpdateRelease> FetchReleaseByTagAsync(string version, CancellationToken ct = default)
    {
        var normalized = NormalizeVersion(version);
        if (normalized.Length == 0)
        {
            throw new UpdateException("Некорректный номер версии: " + version);
        }

        foreach (var tag in new[] { "v" + normalized, normalized })
        {
            try
            {
                var json = await GetStringAsync(
                    $"{ReleasesApiUrl}/tags/{Uri.EscapeDataString(tag)}", ct).ConfigureAwait(false);
                UpdateRelease? release = null;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    release = ParseRelease(doc.RootElement);
                }
                catch (JsonException)
                {
                    // Try the next tag spelling.
                }

                if (release != null)
                {
                    return release;
                }
            }
            catch (UpdateException ex) when (ex.StatusCode == 404)
            {
                // Try the next tag spelling.
            }
        }

        throw new UpdateException($"Выпуск {normalized} не найден на GitHub.", 404);
    }

    /// <summary>Returns the newest published (non-draft, non-prerelease) release older than currentVersion.</summary>
    public static async Task<UpdateRelease> FetchPreviousReleaseAsync(string currentVersion, CancellationToken ct = default)
    {
        var json = await GetStringAsync(ReleasesApiUrl + "?per_page=50", ct).ConfigureAwait(false);
        List<UpdateRelease> releases;
        try
        {
            releases = ParseReleases(json);
        }
        catch (JsonException)
        {
            releases = new List<UpdateRelease>();
        }

        var current = ParseVersion(currentVersion);
        var previous = current == null
            ? null
            : releases.FirstOrDefault(release =>
                ParseVersion(release.Version) is { } version && version.CompareTo(current) < 0);
        return previous ?? throw new UpdateException("Предыдущий выпуск не найден на GitHub.", 404);
    }

    // ------------------------------------------------------------------ checksums

    public static Dictionary<string, string> ParseChecksums(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var hash = parts[0].Trim().ToLowerInvariant();
            var name = string.Join(" ", parts.Skip(1)).Trim().TrimStart('*');
            name = Path.GetFileName(name);
            if (hash.Length == 64 && name.Length > 0)
            {
                result[name] = hash;
            }
        }

        return result;
    }

    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    public static string DescribeException(Exception ex)
    {
        return ex switch
        {
            UpdateException update => update.Message,
            TaskCanceledException => "Превышено время ожидания ответа GitHub.",
            OperationCanceledException => "Операция отменена.",
            HttpRequestException => "Нет связи с GitHub. Проверьте подключение к интернету.",
            IOException io => "Ошибка ввода-вывода: " + io.Message,
            UnauthorizedAccessException => "Нет доступа для записи файлов обновления.",
            _ => ex.Message
        };
    }

    // ------------------------------------------------------------------ download

    public static async Task<(string Path, string Sha256)> DownloadReleaseSetupAsync(
        UpdateRelease release,
        string targetPath,
        Action<double>? progress,
        CancellationToken ct = default,
        Action? verifying = null)
    {
        if (!release.CanInstall || string.IsNullOrEmpty(release.SetupDownloadUrl) ||
            string.IsNullOrEmpty(release.ChecksumsDownloadUrl))
        {
            throw new UpdateException(
                $"В выпуске {release.Version} не найден установщик {SetupAssetName} или файл {ChecksumsAssetName}.");
        }

        var sumsText = await GetStringAsync(release.ChecksumsDownloadUrl, ct).ConfigureAwait(false);
        var sums = ParseChecksums(sumsText);
        if (!sums.TryGetValue(SetupAssetName, out var expected))
        {
            throw new UpdateException($"В {ChecksumsAssetName} не найдена контрольная сумма для {SetupAssetName}.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? ".");
        if (File.Exists(targetPath))
        {
            verifying?.Invoke();
            var existingHash = ComputeSha256(targetPath);
            if (string.Equals(existingHash, expected, StringComparison.OrdinalIgnoreCase))
            {
                progress?.Invoke(1.0);
                return (targetPath, expected);
            }
        }

        await DownloadFileAsync(release.SetupDownloadUrl, targetPath, progress, ct).ConfigureAwait(false);
        verifying?.Invoke();
        var actual = ComputeSha256(targetPath);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                File.Delete(targetPath);
            }
            catch
            {
                // Best effort; the file is never used after a hash mismatch.
            }
            throw new UpdateException(
                "Контрольная сумма загруженного установщика не совпадает с SHA256SUMS.txt. Загрузка отменена.");
        }

        return (targetPath, expected);
    }

    private static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        Action<double>? progress,
        CancellationToken ct)
    {
        var tempPath = destinationPath + ".part";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", $"VPrintRouter-Updater/{ProductInfo.Version}");
            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateHttpException(response);
            }

            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            var total = response.Content.Headers.ContentLength;
            await using (var input = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false))
            await using (var output = new FileStream(
                             tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input
                           .ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token)
                           .ConfigureAwait(false)) > 0)
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total is > 0)
                    {
                        progress?.Invoke(Math.Clamp((double)received / total.Value, 0.0, 1.0));
                    }
                }
            }

            File.Move(tempPath, destinationPath, true);
        }
        catch (UpdateException)
        {
            TryDelete(tempPath);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            TryDelete(tempPath);
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            throw new UpdateException(
                "Превышено время ожидания загрузки обновления. Проверьте подключение к интернету и повторите попытку.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            TryDelete(tempPath);
            throw new UpdateException(DescribeException(ex), ex);
        }
        catch (IOException)
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", $"VPrintRouter-Updater/{ProductInfo.Version}");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateHttpException(response);
            }
            return await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            throw new UpdateException("Превышено время ожидания ответа GitHub.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException(DescribeException(ex), ex);
        }
    }

    private static UpdateException CreateHttpException(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
            string.Equals(values.FirstOrDefault(), "0", StringComparison.Ordinal))
        {
            return new UpdateException(
                "GitHub временно ограничил частоту запросов. Попробуйте проверить обновления позже.", code);
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateException("Выпуск не найден на GitHub.", code);
        }
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return new UpdateException("GitHub отклонил запрос (возможно, превышен лимит обращений).", code);
        }
        return new UpdateException($"GitHub вернул ошибку {code} ({response.ReasonPhrase}).", code);
    }

    // ------------------------------------------------------------------ backups and rollback

    public static string BackupSetupPath(string version) =>
        Path.Combine(BackupsDir, $"VPrintRouterSetup-{NormalizeVersion(version)}.exe");

    public static string BackupHashPath(string version) => BackupSetupPath(version) + ".sha256";

    public static string DownloadSetupPath(string version) =>
        Path.Combine(DownloadsDir, $"VPrintRouterSetup-{NormalizeVersion(version)}.exe");

    public static UpdateBackupInfo? TryGetValidBackup(string version)
    {
        var normalized = NormalizeVersion(version);
        if (normalized.Length == 0)
        {
            return null;
        }

        var path = BackupSetupPath(normalized);
        if (!File.Exists(path))
        {
            return null;
        }

        var hashPath = BackupHashPath(normalized);
        string? expected = null;
        try
        {
            if (File.Exists(hashPath))
            {
                expected = File.ReadAllText(hashPath).Trim().ToLowerInvariant();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read backup checksum '{hashPath}': {ex.Message}");
        }

        string actual;
        try
        {
            actual = ComputeSha256(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Could not verify backup setup '{path}': {ex.Message}");
            return null;
        }

        // A backup is only trusted when the checksum written by the updater is present and
        // matches, and the executable reports the expected product version.
        if (expected is not { Length: 64 })
        {
            AppLog.Warn($"Backup setup for {normalized} has no checksum sidecar and was removed: '{path}'.");
            TryDelete(path);
            return null;
        }
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ||
            !SetupFileMatchesVersion(path, normalized))
        {
            AppLog.Warn($"Backup setup for {normalized} failed verification and was removed: '{path}'.");
            TryDelete(path);
            TryDelete(hashPath);
            return null;
        }

        return new UpdateBackupInfo(normalized, path, actual);
    }

    public static List<string> GetCachedBackupVersions()
    {
        var result = new List<string>();
        try
        {
            if (!Directory.Exists(BackupsDir))
            {
                return result;
            }

            const string prefix = "VPrintRouterSetup-";
            foreach (var file in Directory.EnumerateFiles(BackupsDir, "VPrintRouterSetup-*.exe"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var version = NormalizeVersion(name[prefix.Length..]);
                if (version.Length > 0)
                {
                    result.Add(version);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not scan update backups: " + ex.Message);
        }

        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(version => ParseVersion(version) ?? new Version(0, 0, 0))
            .ToList();
    }

    /// <summary>Finds the newest valid cached backup older than currentVersion. The hint
    /// (the version recorded before the last update) is preferred when its backup exists.</summary>
    public static UpdateBackupInfo? FindRollbackBackup(string currentVersion, string? previousHint)
    {
        var current = ParseVersion(currentVersion);
        if (current == null)
        {
            return null;
        }

        var hint = NormalizeVersion(previousHint);
        if (hint.Length > 0 && ParseVersion(hint) is { } hintedVersion && hintedVersion.CompareTo(current) < 0)
        {
            var hinted = TryGetValidBackup(hint);
            if (hinted != null)
            {
                return hinted;
            }
        }

        foreach (var version in GetCachedBackupVersions())
        {
            if (ParseVersion(version) is { } parsed && parsed.CompareTo(current) < 0)
            {
                var backup = TryGetValidBackup(version);
                if (backup != null)
                {
                    return backup;
                }
            }
        }

        return null;
    }

    /// <summary>Makes sure a verified installer for the given (normally the currently installed)
    /// version is cached in the backups folder. Prefers the setup copy installed with the app
    /// and falls back to the matching GitHub release.</summary>
    public static async Task<UpdateBackupInfo> EnsureBackupForVersionAsync(
        string version,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        var normalized = NormalizeVersion(version);
        if (normalized.Length == 0)
        {
            throw new UpdateException("Некорректный номер версии для резервной копии.");
        }

        var existing = TryGetValidBackup(normalized);
        if (existing != null)
        {
            return existing;
        }

        Directory.CreateDirectory(BackupsDir);
        var target = BackupSetupPath(normalized);
        var hashPath = BackupHashPath(normalized);

        var installed = InstalledSetupPath;
        if (File.Exists(installed) && SetupFileMatchesVersion(installed, normalized))
        {
            try
            {
                var temp = target + ".tmp";
                await Task.Run(() => File.Copy(installed, temp, true), ct).ConfigureAwait(false);
                File.Move(temp, target, true);
                var hash = ComputeSha256(target);
                WriteSidecarHash(hashPath, hash);
                return new UpdateBackupInfo(normalized, target, hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(target + ".tmp");
                AppLog.Warn(
                    $"Could not copy the installed setup for backup ({ex.Message}); trying GitHub release v{normalized}.");
            }
        }

        var release = await FetchReleaseByTagAsync(normalized, ct).ConfigureAwait(false);
        var (path, sha) = await DownloadReleaseSetupAsync(release, target, progress, ct).ConfigureAwait(false);
        WriteSidecarHash(hashPath, sha);
        return new UpdateBackupInfo(normalized, path, sha);
    }

    /// <summary>Prepares the previous-version installer for a rollback: uses a verified local
    /// backup when available, otherwise downloads the matching GitHub release.</summary>
    public static async Task<PreparedUpdate> PrepareRollbackSetupAsync(
        string currentVersion,
        string? previousHint,
        Action<double>? progress = null,
        CancellationToken ct = default,
        Action? verifying = null)
    {
        var current = ParseVersion(currentVersion)
            ?? throw new UpdateException("Некорректный номер текущей версии.");

        var cached = FindRollbackBackup(currentVersion, previousHint);
        if (cached != null)
        {
            return new PreparedUpdate(cached.Version, cached.SetupPath, cached.Sha256, currentVersion, IsRollback: true);
        }

        var hint = NormalizeVersion(previousHint);
        UpdateRelease? release = null;
        if (hint.Length > 0 && ParseVersion(hint) is { } hintVersion && hintVersion.CompareTo(current) < 0)
        {
            try
            {
                release = await FetchReleaseByTagAsync(NormalizeVersion(hintVersion), ct).ConfigureAwait(false);
            }
            catch (UpdateException ex) when (ex.StatusCode == 404)
            {
                release = null;
            }
        }

        release ??= await FetchPreviousReleaseAsync(currentVersion, ct).ConfigureAwait(false);

        Directory.CreateDirectory(BackupsDir);
        var targetPath = BackupSetupPath(release.Version);
        var (path, sha) = await DownloadReleaseSetupAsync(release, targetPath, progress, ct, verifying).ConfigureAwait(false);
        WriteSidecarHash(BackupHashPath(release.Version), sha);
        return new PreparedUpdate(release.Version, path, sha, currentVersion, IsRollback: true);
    }

    public static bool SetupFileMatchesVersion(string path, string version)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            foreach (var text in new[] { info.ProductVersion, info.FileVersion })
            {
                var parsed = ParseVersion(text);
                if (parsed != null && IsSameVersion(NormalizeVersion(parsed), version))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Unreadable version information means the file cannot be trusted as a backup.
        }
        return false;
    }

    // ------------------------------------------------------------------ launching

    /// <summary>Starts the setup with /S /launch elevated (UAC). Returns false when elevation
    /// was cancelled or the process could not be started; error contains a Russian message.</summary>
    public static bool TryLaunchInstaller(string setupPath, out string error)
    {
        error = string.Empty;
        try
        {
            if (!File.Exists(setupPath))
            {
                error = "Файл установщика не найден: " + setupPath;
                return false;
            }

            var psi = new ProcessStartInfo(setupPath, InstallerArguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(setupPath) ?? Environment.CurrentDirectory
            };
            var process = Process.Start(psi);
            if (process == null)
            {
                error = "Не удалось запустить установщик.";
                return false;
            }
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "Запуск установщика отменён: не предоставлены права администратора.";
            return false;
        }
        catch (Exception ex)
        {
            error = "Не удалось запустить установщик: " + ex.Message;
            return false;
        }
    }

    // ------------------------------------------------------------------ state

    public static UpdateState LoadState()
    {
        try
        {
            if (File.Exists(StateFile))
            {
                return JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StateFile), StateJsonOptions)
                       ?? new UpdateState();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not read update state: " + ex.Message);
        }
        return new UpdateState();
    }

    public static void SaveState(UpdateState state)
    {
        try
        {
            Directory.CreateDirectory(UpdateRootDir);
            var tempFile = StateFile + ".tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(state, StateJsonOptions));
            File.Move(tempFile, StateFile, true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not save update state: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static void WriteSidecarHash(string hashPath, string hash)
    {
        try
        {
            File.WriteAllText(hashPath, hash.Trim().ToLowerInvariant() + Environment.NewLine);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not write update checksum '{hashPath}': {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;
    }
}
