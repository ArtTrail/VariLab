using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VariLab.Services;

/// <summary>A newer release. <see cref="SignatureUrl"/> is the detached ECDSA signature
/// (<c>&lt;asset&gt;.sig</c>) when the release publishes one — present only for the Windows
/// Setup .exe self-update path, null otherwise.</summary>
public record UpdateInfo(string Version, string AssetName, string DownloadUrl, string? SignatureUrl = null);

/// <summary>One published release, for the "Previous Versions" picker. <see cref="HasAsset"/> is
/// false when the release has no downloadable asset for the current platform (shown grayed, not
/// downloadable).</summary>
public record ReleaseInfo(string Version, string Released, string AssetName, string DownloadUrl, bool HasAsset);

/// <summary>Checks GitHub Releases for a newer VariLab version — same pattern as TransitLab's
/// own UpdateService. The plain zip/dmg path (CheckAsync) works on all platforms; the Windows
/// Inno-installer self-update path (CheckInstallerAsync / IsSelfUpdateCapable /
/// LaunchSilentInstall) mirrors TransitLab's and only activates for a copy actually installed
/// via VariLab-Setup-*.exe (see installer\VariLab.iss).</summary>
public static class UpdateService
{
    private const string AllApiUrl = "https://api.github.com/repos/ArtTrail/VariLab/releases";

    // SPKI (base64) of the ECDSA P-256 public key whose private half signs release installers.
    // The private key lives OFFLINE at C:\Users\Art\.varilab-signing\varilab_signing.pem and never
    // enters the repo/mirror. Generated + signed with the SignRelease tool (SignRelease\Program.cs);
    // verifier below must match its DSASignatureFormat.Rfc3279DerSequence + SHA-256 pair.
    private const string SigningPublicKeyB64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE3a+/LNPNhZPbcgA4dP89OyeukBvO5rJ7XIRq05nsc2nXJHIL6Zwf6lozqSUDqXHerJVy5D8evxknSQcU11YfNg==";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "VariLab-UpdateChecker" } },
    };

    // Matches a real VariLab version tag ("v1.5.1" or "1.5.1") — guards against this repo ever
    // hosting a non-app release tag the way TransitLab's repo does for unrelated data.
    private static readonly Regex AppVersionTagPattern = new(@"^v?\d+\.\d+\.\d+$", RegexOptions.Compiled);

    public static async Task<UpdateInfo?> CheckAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            var root = await FindLatestAppReleaseAsync(ct);
            var tag = root?["tag_name"]?.GetValue<string>();
            if (tag is null) return null;

            var latestVersion = tag.TrimStart('v');
            if (!IsNewer(latestVersion, currentVersion)) return null;

            var assets = root?["assets"]?.AsArray();
            if (assets is null) return null;

            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>() ?? "";
                var url  = asset?["browser_download_url"]?.GetValue<string>() ?? "";
                if (MatchesThisPlatform(name))
                    return new UpdateInfo(latestVersion, name, url);
            }
        }
        catch { }
        return null;
    }

    public static async Task DownloadFileAsync(
        string url, string dest, IProgress<(long done, long total)>? progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1L;
        await using var src  = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(dest, FileMode.Create, FileAccess.Write);
        var buf = new byte[81920];
        long done = 0;
        int  read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            await file.WriteAsync(buf.AsMemory(0, read), ct);
            done += read;
            progress?.Report((done, total));
        }
    }

    // ── Windows Inno-installer self-update path (mirrors TransitLab's) ─────────
    // Fixed AppId GUID from installer\VariLab.iss — identifies the Inno-managed install's
    // uninstall registry entry regardless of what folder the user chose during setup.
    private const string InstallerAppId = "{5C51BDAC-BBAC-49F9-830F-920AA743B664}_is1";

    /// <summary>Looks for a Setup .exe asset (VariLab-Setup-vX.Y.Z.exe, built by
    /// installer\VariLab.iss) on the latest release — the self-update path, distinct from
    /// CheckAsync's plain zip/dmg. Windows only; Inno installers don't exist on other platforms.</summary>
    public static async Task<UpdateInfo?> CheckInstallerAsync(string currentVersion, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var root = await FindLatestAppReleaseAsync(ct);
            var tag = root?["tag_name"]?.GetValue<string>();
            if (tag is null) return null;

            var latestVersion = tag.TrimStart('v');
            if (!IsNewer(latestVersion, currentVersion)) return null;

            var assets = root?["assets"]?.AsArray();
            if (assets is null) return null;

            // First pass: collect every asset's download URL by name, so the Setup .exe can be
            // paired with its detached "<exe>.sig" regardless of the order GitHub lists them.
            var urlByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>();
                var url  = asset?["browser_download_url"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url))
                    urlByName[name] = url;
            }

            foreach (var (name, url) in urlByName)
            {
                if (name.StartsWith("VariLab-Setup-", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    urlByName.TryGetValue(name + ".sig", out var sigUrl);
                    return new UpdateInfo(latestVersion, name, url, sigUrl);
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Verifies a downloaded installer against its detached signature using the embedded
    /// public key — SHA-256 of the file, ECDSA-P256, DER (Rfc3279DerSequence), matching the
    /// SignRelease tool. Returns false on any failure (bad signature, download error, tampering)
    /// so the caller can refuse to launch an unverified installer.</summary>
    public static async Task<bool> VerifyInstallerAsync(string installerPath, string signatureUrl, CancellationToken ct = default)
    {
        try
        {
            byte[] hash;
            await using (var fs = File.OpenRead(installerPath))
                hash = await SHA256.HashDataAsync(fs, ct);

            var sig = await Http.GetByteArrayAsync(signatureUrl, ct);

            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(SigningPublicKeyB64), out _);
            return ec.VerifyHash(hash, sig, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch { return false; }
    }

    /// <summary>True when this running instance is an Inno-managed install (installer\VariLab.iss)
    /// — found via its fixed-AppId uninstall registry entry, with the entry's InstallLocation
    /// matching where this process is actually running from. A portable/manually-placed copy (the
    /// win-x64 zip) always returns false, since silently reinstalling over it would create a
    /// second, separate install rather than upgrading the running one.</summary>
    public static bool IsSelfUpdateCapable()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var installLocation = GetInstallerInstallLocation();
            if (string.IsNullOrWhiteSpace(installLocation)) return false;

            var runningDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            return string.Equals(runningDir, installLocation.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static string? GetInstallerInstallLocation()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{InstallerAppId}");
        return key?.GetValue("InstallLocation") as string;
    }

    /// <summary>Launches the downloaded Setup .exe silently. Inno's Restart Manager-based
    /// CloseApplications detects the file lock this running instance holds on VariLab.exe and
    /// closes it — /CLOSEAPPLICATIONS answers that silently. The installer's own [Run] section
    /// then reopens VariLab once the install finishes.</summary>
    public static void LaunchSilentInstall(string installerPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName        = installerPath,
            Arguments       = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            UseShellExecute = true,
        });
    }

    private static async Task<JsonNode?> FindLatestAppReleaseAsync(CancellationToken ct)
    {
        var json  = await Http.GetStringAsync(AllApiUrl, ct);
        var array = JsonNode.Parse(json)?.AsArray();
        if (array is null) return null;

        foreach (var release in array)
        {
            var tag = release?["tag_name"]?.GetValue<string>();
            if (tag is not null && AppVersionTagPattern.IsMatch(tag))
                return release;
        }
        return null;
    }

    /// <summary>VariLab's actual release asset names don't follow one consistent
    /// "-platform-" convention across platforms (e.g. "VariLab_v1.2.1_Windows.zip" vs.
    /// "VariLab-v1.2.1-osx-arm64.dmg" / "-linux-x64.zip") — matched directly against what's
    /// actually published rather than assuming TransitLab's win-x64/osx-arm64/linux-x64 scheme.</summary>
    private static bool MatchesThisPlatform(string assetName)
    {
        if (OperatingSystem.IsWindows())
            return assetName.Contains("Windows", StringComparison.OrdinalIgnoreCase) &&
                   assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsMacOS())
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            return assetName.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
                   assetName.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase);
        }

        return assetName.Contains("linux-x64", StringComparison.OrdinalIgnoreCase) &&
               assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNewer(string latest, string current)
    {
        if (!Version.TryParse(latest,  out var l)) return false;
        if (!Version.TryParse(current, out var c)) return false;
        return l > c;
    }

    /// <summary>Short platform id for the Previous Versions window's "Platform:" label — purely
    /// cosmetic. Actual per-platform asset matching uses <see cref="MatchesThisPlatform"/>, which
    /// knows VariLab's own (non-uniform) asset-naming scheme.</summary>
    public static string GetPlatformId()
    {
        if (OperatingSystem.IsWindows()) return "Windows (win-x64)";
        if (OperatingSystem.IsMacOS())
            return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.Arm64 ? "macOS (osx-arm64)" : "macOS (osx-x64)";
        return "Linux (linux-x64)";
    }

    /// <summary>Every published VariLab release (newest first), each paired with its asset for the
    /// current platform when one exists — backs the Previous Versions picker. Non-app release tags
    /// (should this repo ever host any) are filtered out by <see cref="AppVersionTagPattern"/>.</summary>
    public static async Task<List<ReleaseInfo>> GetAllReleasesAsync(CancellationToken ct = default)
    {
        var result = new List<ReleaseInfo>();
        try
        {
            var json  = await Http.GetStringAsync(AllApiUrl, ct);
            var array = JsonNode.Parse(json)?.AsArray();
            if (array is null) return result;

            foreach (var release in array)
            {
                var tag = release?["tag_name"]?.GetValue<string>();
                if (tag is null || !AppVersionTagPattern.IsMatch(tag)) continue;

                var version  = tag.TrimStart('v');
                var rawDate  = release?["published_at"]?.GetValue<string>() ?? "";
                var released = DateTime.TryParse(rawDate, out var dt) ? dt.ToString("yyyy-MM-dd") : rawDate;

                var assets = release?["assets"]?.AsArray();
                string assetName = "", downloadUrl = "";
                bool hasAsset = false;
                if (assets is not null)
                {
                    foreach (var asset in assets)
                    {
                        var name = asset?["name"]?.GetValue<string>() ?? "";
                        var url  = asset?["browser_download_url"]?.GetValue<string>() ?? "";
                        if (MatchesThisPlatform(name))
                        {
                            assetName   = name;
                            downloadUrl = url;
                            hasAsset    = true;
                            break;
                        }
                    }
                }

                result.Add(new ReleaseInfo(version, released, assetName, downloadUrl, hasAsset));
            }
        }
        catch { }
        return result;
    }
}
