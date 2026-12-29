using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Melodium.Services;

public class UpdateCheckResult
{
    public bool IsSuccess { get; set; }
    public string? ErrorMessage { get; set; }
    public bool IsUpdateAvailable { get; set; }
    public Version CurrentVersion { get; set; } = new(1, 0, 0, 0);
    public Version? LatestVersion { get; set; }
    public string? LatestVersionTag { get; set; }
    public string? ReleaseTitle { get; set; }
    public string? ReleaseNotes { get; set; }
    public string? ReleaseUrl { get; set; }
    public string? DownloadUrl { get; set; }
    public string? DownloadFileName { get; set; }
    public long DownloadFileSize { get; set; }
    public string? DownloadSha256 { get; set; }
}

public class UpdateDownloadProgressInfo
{
    public double ProgressPercentage { get; set; }
    public long BytesReceived { get; set; }
    public long TotalBytes { get; set; }

    public UpdateDownloadProgressInfo(double progressPercentage, long bytesReceived, long totalBytes)
    {
        ProgressPercentage = progressPercentage;
        BytesReceived = bytesReceived;
        TotalBytes = totalBytes;
    }
}

public class UpdateService
{
    private const long MaxInstallerSizeBytes = 300L * 1024 * 1024; // 300 MB
    private const string DefaultReleasesPageUrl = "https://github.com/LolFailKO352/Melodium/releases";
    private static readonly Regex Sha256HexRegex = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private static readonly string[] Repositories = new[]
    {
        "LolFailKO352/Melodium"
    };

    public UpdateService()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Melodium-App", GetCurrentVersion().ToString()));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    private static string GetUpdatesRootDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Melodium", "Updates");
    }

    public static Version GetCurrentVersion()
    {
        var asm = typeof(UpdateService).Assembly;
        var ver = asm.GetName().Version;
        if (ver != null && ver != new Version(0, 0, 0, 0))
        {
            return ver;
        }

        var infoVerAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoVerAttr?.InformationalVersion))
        {
            var parsed = ParseVersionString(infoVerAttr.InformationalVersion);
            if (parsed != null) return parsed;
        }

        return new Version(2, 1, 4, 0);
    }

    public static string GetCurrentVersionDisplay()
    {
        var ver = GetCurrentVersion();
        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var currentVersion = GetCurrentVersion();
        Exception? lastException = null;

        foreach (var repo in Repositories)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

                var result = await QueryReleaseForRepoAsync(repo, currentVersion, timeoutCts.Token);
                if (result != null && result.IsSuccess)
                {
                    return result;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        return new UpdateCheckResult
        {
            IsSuccess = false,
            CurrentVersion = currentVersion,
            ErrorMessage = lastException != null ? lastException.Message : "Nepodařilo se načíst informace o aktualizacích z GitHubu."
        };
    }

    private async Task<UpdateCheckResult?> QueryReleaseForRepoAsync(string repo, Version currentVersion, CancellationToken cancellationToken)
    {
        string url = $"https://api.github.com/repos/{repo}/releases/latest";
        using var response = await SendGetWithTrustedGitHubRedirectsAsync(url, allowAssetDomains: false, HttpCompletionOption.ResponseContentRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Fallback na seznam vydání (pouze stabilní, nikoli draft/prerelease)
            string allUrl = $"https://api.github.com/repos/{repo}/releases";
            using var allResponse = await SendGetWithTrustedGitHubRedirectsAsync(allUrl, allowAssetDomains: false, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!allResponse.IsSuccessStatusCode) return null;

            var allJson = await SecurityValidators.ReadResponseStringWithLimitAsync(allResponse.Content, 1024 * 1024, cancellationToken);
            if (string.IsNullOrWhiteSpace(allJson)) return null;

            using var allDoc = JsonDocument.Parse(allJson);
            if (allDoc.RootElement.ValueKind != JsonValueKind.Array || allDoc.RootElement.GetArrayLength() == 0)
                return null;

            foreach (var rel in allDoc.RootElement.EnumerateArray())
            {
                bool isDraft = rel.TryGetProperty("draft", out var dProp) && dProp.ValueKind == JsonValueKind.True;
                bool isPrerelease = rel.TryGetProperty("prerelease", out var pProp) && pProp.ValueKind == JsonValueKind.True;
                if (isDraft || isPrerelease) continue;

                return ParseReleaseJson(rel, currentVersion);
            }

            return null;
        }

        var json = await SecurityValidators.ReadResponseStringWithLimitAsync(response.Content, 512 * 1024, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        return ParseReleaseJson(doc.RootElement, currentVersion);
    }

    private UpdateCheckResult ParseReleaseJson(JsonElement releaseEl, Version currentVersion)
    {
        string tagName = releaseEl.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
        string releaseTitle = releaseEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? tagName : tagName;
        string body = releaseEl.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
        string rawHtmlUrl = releaseEl.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() ?? "" : "";
        string safeHtmlUrl = SecurityValidators.IsTrustedGitHubUrl(rawHtmlUrl, allowAssetDomains: false)
            ? rawHtmlUrl
            : DefaultReleasesPageUrl;

        var parsedLatestVersion = ParseVersionString(tagName) ?? ParseVersionString(releaseTitle) ?? new Version(0, 0, 0, 0);

        string? downloadUrl = null;
        string? downloadFileName = null;
        long downloadFileSize = 0;
        string? downloadSha256 = null;

        if (releaseEl.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            // Z bezpečnostních důvodů akceptujeme pouze .msi balíčky z důvěryhodné HTTPS domény GitHubu
            foreach (var asset in assetsEl.EnumerateArray())
            {
                string rawAssetName = asset.TryGetProperty("name", out var aNameProp) ? aNameProp.GetString() ?? "" : "";
                string safeAssetName = Path.GetFileName(rawAssetName);
                if (!safeAssetName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) continue;

                string? candidateUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
                if (!SecurityValidators.IsTrustedGitHubUrl(candidateUrl, allowAssetDomains: true)) continue;

                downloadFileName = safeAssetName;
                downloadUrl = candidateUrl;
                downloadFileSize = asset.TryGetProperty("size", out var sizeProp) ? sizeProp.GetInt64() : 0;

                if (asset.TryGetProperty("digest", out var digestProp))
                {
                    downloadSha256 = ParseSha256Digest(digestProp.GetString());
                }
                break;
            }
        }

        bool isUpdateAvailable = CompareVersions(parsedLatestVersion, currentVersion) > 0;

        return new UpdateCheckResult
        {
            IsSuccess = true,
            IsUpdateAvailable = isUpdateAvailable,
            CurrentVersion = currentVersion,
            LatestVersion = parsedLatestVersion,
            LatestVersionTag = tagName,
            ReleaseTitle = releaseTitle,
            ReleaseNotes = body,
            ReleaseUrl = safeHtmlUrl,
            DownloadUrl = downloadUrl,
            DownloadFileName = downloadFileName ?? "Melodium-Setup-x64.msi",
            DownloadFileSize = downloadFileSize,
            DownloadSha256 = downloadSha256
        };
    }

    private static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string value = digest.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value.Substring("sha256:".Length).Trim();
        }
        return Sha256HexRegex.IsMatch(value) ? value.ToLowerInvariant() : null;
    }

    private static bool IsTrustedGitHubApiOrAssetUrl(string url, bool allowAssetDomains)
    {
        if (SecurityValidators.IsTrustedGitHubUrl(url, allowAssetDomains))
            return true;

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) &&
            uri.AbsolutePath.StartsWith("/repos/LolFailKO352/Melodium/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private async Task<HttpResponseMessage> SendGetWithTrustedGitHubRedirectsAsync(
        string url,
        bool allowAssetDomains,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        string currentUrl = url;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!IsTrustedGitHubApiOrAssetUrl(currentUrl, allowAssetDomains))
            {
                throw new InvalidOperationException("Odmítnut požadavek na nedůvěryhodnou adresu aktualizace.");
            }

            var response = await _httpClient.GetAsync(currentUrl, completionOption, cancellationToken);
            int status = (int)response.StatusCode;

            if (hop < 5 &&
                (status == 301 || status == 302 || status == 303 || status == 307 || status == 308) &&
                response.Headers.Location != null)
            {
                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(new Uri(currentUrl), response.Headers.Location);

                response.Dispose();
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }

            return response;
        }

        throw new InvalidOperationException("Příliš mnoho přesměrování při stahování aktualizace.");
    }

    public async Task<string> DownloadUpdateAsync(
        string downloadUrl,
        string fileName,
        IProgress<UpdateDownloadProgressInfo>? progress,
        CancellationToken cancellationToken = default,
        string? expectedSha256 = null)
    {
        if (!SecurityValidators.IsTrustedGitHubUrl(downloadUrl, allowAssetDomains: true))
        {
            throw new InvalidOperationException("Adresa stažení aktualizace nepochází z důvěryhodného GitHub repozitáře Melodium.");
        }

        string updatesRoot = GetUpdatesRootDirectory();
        Directory.CreateDirectory(updatesRoot);
        CleanupOldUpdateDirectories(updatesRoot);

        // Nikdy neodvozovat cestu ze vzdáleného fileName — použít izolovaný podadresář a pevný bezpečný název .msi
        string sessionDir = Path.Combine(updatesRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionDir);
        string destinationFilePath = Path.Combine(sessionDir, "Melodium-Setup-x64.msi");

        using var response = await SendGetWithTrustedGitHubRedirectsAsync(
            downloadUrl,
            allowAssetDomains: true,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? -1L;
        if (totalBytes > MaxInstallerSizeBytes)
        {
            throw new InvalidDataException("Stažený aktualizační balíček překračuje povolenou maximální velikost.");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using (var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (var destStream = new FileStream(destinationFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                {
                    totalRead += bytesRead;
                    if (totalRead > MaxInstallerSizeBytes)
                    {
                        throw new InvalidDataException("Stažený aktualizační balíček překročil povolenou maximální velikost.");
                    }

                    hasher.AppendData(buffer, 0, bytesRead);
                    await destStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);

                    if (totalBytes > 0)
                    {
                        double percentage = Math.Round((double)totalRead / totalBytes * 100.0, 1);
                        progress?.Report(new UpdateDownloadProgressInfo(percentage, totalRead, totalBytes));
                    }
                }
            }

            string? normalizedExpected = ParseSha256Digest(expectedSha256);
            if (!string.IsNullOrEmpty(normalizedExpected))
            {
                byte[] actualHash = hasher.GetHashAndReset();
                byte[] expectedHash = Convert.FromHexString(normalizedExpected);
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException("Kontrola integrity (SHA-256) staženého instalátoru selhala. Aktualizace byla zrušena.");
                }
            }
        }
        catch
        {
            try { if (File.Exists(destinationFilePath)) File.Delete(destinationFilePath); } catch { }
            try { if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, recursive: true); } catch { }
            throw;
        }

        return destinationFilePath;
    }

    private static void CleanupOldUpdateDirectories(string updatesRoot)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(updatesRoot))
            {
                try
                {
                    var info = new DirectoryInfo(dir);
                    if (info.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1))
                    {
                        info.Delete(recursive: true);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public void LaunchInstallerAndExit(string installerFilePath)
    {
        if (string.IsNullOrWhiteSpace(installerFilePath) || !File.Exists(installerFilePath))
        {
            throw new FileNotFoundException("Instalační soubor nebyl nalezen.", installerFilePath);
        }

        string fullInstallerPath = Path.GetFullPath(installerFilePath);
        string updatesRoot = GetUpdatesRootDirectory();

        if (!fullInstallerPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
            !SecurityValidators.IsPathInsideDirectory(fullInstallerPath, updatesRoot))
        {
            throw new InvalidOperationException("Odmítnuto spuštění instalátoru mimo důvěryhodnou složku aktualizací.");
        }

        // Přímé spuštění msiexec.exe pomocí ArgumentList (bez .cmd dávky v %TEMP% a bez rizika injekce argumentů)
        string msiexecPath = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = File.Exists(msiexecPath) ? msiexecPath : "msiexec.exe",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("/i");
        startInfo.ArgumentList.Add(fullInstallerPath);
        startInfo.ArgumentList.Add("/passive");
        startInfo.ArgumentList.Add("/norestart");

        Process.Start(startInfo);

        // Ukončit aplikaci Melodium pro bezproblémový přepis souborů instalátorem
        Task.Run(async () =>
        {
            await Task.Delay(350);
            App.ExitApplication();
        });
    }

    public static Version? ParseVersionString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var match = Regex.Match(text, @"(?:v|version|release)?\s*([0-9]+(?:\.[0-9]+)+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            match = Regex.Match(text, @"([0-9]+\.[0-9]+(?:\.[0-9]+)?)");
        }

        if (match.Success)
        {
            var parts = match.Groups[1].Value.Split('.');
            int major = parts.Length > 0 && int.TryParse(parts[0], out int ma) ? ma : 0;
            int minor = parts.Length > 1 && int.TryParse(parts[1], out int mi) ? mi : 0;
            int build = parts.Length > 2 && int.TryParse(parts[2], out int bu) ? bu : 0;
            int revision = parts.Length > 3 && int.TryParse(parts[3], out int re) ? re : 0;
            return new Version(major, minor, build, revision);
        }

        return null;
    }

    public static int CompareVersions(Version v1, Version v2)
    {
        int c = v1.Major.CompareTo(v2.Major);
        if (c != 0) return c;
        c = v1.Minor.CompareTo(v2.Minor);
        if (c != 0) return c;
        c = Math.Max(0, v1.Build).CompareTo(Math.Max(0, v2.Build));
        if (c != 0) return c;
        return Math.Max(0, v1.Revision).CompareTo(Math.Max(0, v2.Revision));
    }
}
