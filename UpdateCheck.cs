using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PCMonitor;

/// <summary>
/// Release signing. Every release exe is signed with a private key that never leaves the developer's PC
/// (%USERPROFILE%\.pcmonitor-signing\update.key, not in the repo). The app only installs a download whose
/// signature matches the public key below, so a hijacked GitHub account or release page can't push an update.
/// </summary>
public static class UpdateSigning
{
    /// <summary>ECDSA P-256 public key (SubjectPublicKeyInfo, base64).</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE8vR4bTmItYzKb5C/5Fi5Imbeur/wItHelgTcpSopdms3+kzRwd8n2n5eouadgFDxLXoYMnOmbztd31XBgafIBQ==";

    /// <summary>`--gen-signing-key path`: writes a new private key to path and its public key to path.pub.</summary>
    public static void GenerateKey(string keyFile)
    {
        if (File.Exists(keyFile)) throw new IOException("A key already exists at " + keyFile + "; refusing to overwrite it.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFile))!);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllText(keyFile, Convert.ToBase64String(ec.ExportPkcs8PrivateKey()));
        File.WriteAllText(keyFile + ".pub", Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>`--sign file keyfile`: writes file.sig (base64 signature over the file's SHA-256).</summary>
    public static void Sign(string file, string keyFile)
    {
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(keyFile).Trim()), out _);
        using var f = File.OpenRead(file);
        File.WriteAllText(file + ".sig", Convert.ToBase64String(ec.SignData(f, HashAlgorithmName.SHA256)));
    }

    /// <summary>True only when <paramref name="sig"/> (base64) is a valid signature of the file by <paramref name="publicKey"/>.</summary>
    public static bool Verify(string file, string sig, string publicKey = PublicKey)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            using var f = File.OpenRead(file);
            return ec.VerifyData(f, Convert.FromBase64String(sig.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or IOException) { return false; }
    }
}

/// <summary>The newest release on GitHub and the files the app can update itself from.</summary>
public sealed record ReleaseInfo(Version Version, string PageUrl, string? ExeUrl, long ExeSize, string? SigUrl)
{
    /// <summary>Only a release with a signed exe can be installed in the background; others get a link to the page.</summary>
    public bool CanSelfUpdate => ExeUrl != null && SigUrl != null && ExeSize > 0;
}

/// <summary>
/// Asks GitHub for the latest release (at most every 12 hours, nothing sent but the request itself), downloads a newer
/// signed exe into the update folder and leaves the rest to the usual "Restart to update" flow.
/// </summary>
public static class UpdateCheck
{
    public const string Repo = "4zeee/pcmonitor";
    public static string ApiUrl => $"https://api.github.com/repos/{Repo}/releases/latest";
    public static string PageUrl => $"https://github.com/{Repo}/releases/latest";
    const long MaxSize = 400_000_000;

    /// <summary>Reads GitHub's release JSON. Null when it isn't a usable release.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
            if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver)) return null;
            string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? PageUrl : PageUrl;
            string exeName = $"PCMonitor-{ver.ToString(3)}-win-x64.exe";
            string? exeUrl = null, sigUrl = null; long size = 0;
            if (root.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                {
                    string name = a.GetProperty("name").GetString() ?? "";
                    string url = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (!url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Equals(exeName, StringComparison.OrdinalIgnoreCase)) { exeUrl = url; size = a.GetProperty("size").GetInt64(); }
                    else if (name.Equals(exeName + ".sig", StringComparison.OrdinalIgnoreCase)) sigUrl = url;
                }
            return new ReleaseInfo(ver, page, exeUrl, size, sigUrl);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    static HttpClient Client(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PCMonitor-update-check");
        return http;
    }

    public static async Task<ReleaseInfo?> FetchAsync(CancellationToken ct = default)
    {
        using var http = Client(TimeSpan.FromSeconds(20));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.GetAsync(ApiUrl, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// Downloads the release exe next to <paramref name="updateDir"/>, checks its signature, and only then moves it in as
    /// PCMonitor.exe. Anything that fails the check is deleted.
    /// </summary>
    public static async Task<string> DownloadAsync(ReleaseInfo r, string updateDir, CancellationToken ct = default, string publicKey = UpdateSigning.PublicKey)
    {
        if (!r.CanSelfUpdate) throw new InvalidOperationException("This release has no signed exe.");
        if (r.ExeSize > MaxSize) throw new InvalidDataException("Unexpected download size.");
        Directory.CreateDirectory(updateDir);
        string tmp = Path.Combine(updateDir, "PCMonitor.exe.download");
        string sig;
        try
        {
        using (var http = Client(TimeSpan.FromMinutes(30)))
        {
            sig = await http.GetStringAsync(r.SigUrl, ct);
            using var resp = await http.GetAsync(r.ExeUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength is long len && len != r.ExeSize) throw new InvalidDataException("Unexpected download size.");
            await using var fs = File.Create(tmp);
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[1 << 16]; long total = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                total += n;
                if (total > r.ExeSize) throw new InvalidDataException("Unexpected download size.");
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
        }
        catch { try { File.Delete(tmp); } catch (IOException) { } throw; }
        if (!UpdateSigning.Verify(tmp, sig, publicKey))
        {
            File.Delete(tmp);
            throw new InvalidDataException("The download's signature didn't match, so it was deleted.");
        }
        string dest = Path.Combine(updateDir, "PCMonitor.exe");
        File.Move(tmp, dest, true);
        return dest;
    }
}
