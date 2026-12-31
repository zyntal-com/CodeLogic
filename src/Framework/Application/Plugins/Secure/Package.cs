using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>plugin.json of a secure plugin. <paramref name="Id"/> follows the usual naming, for example
/// <c>MyApplication.Something.Plugin</c>, and the DLL is named after it.</summary>
/// <param name="Id">Unique ID, ending in <c>.Plugin</c>.</param>
/// <param name="Version">Version such as 1.0.0.</param>
/// <param name="EntryType">Full name of the <see cref="PortablePlugin"/> class.</param>
/// <param name="Requests">Everything the plugin asks for. The application decides what it gets.</param>
/// <param name="Name">Display name. Defaults to the ID.</param>
public sealed record PackageManifest(string Id, string Version, string EntryType, string[] Requests, string? Name = null)
{
    /// <summary>File name of the plugin's DLL.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Assembly => Id + ".dll";
}

/// <summary>Content identity obtained without loading code.</summary>
public sealed record PackageReview(PackageManifest Manifest, string Digest);

/// <summary>Exact host-side command grant.</summary>
internal sealed record CommandGrant(string Operation, string Permission, string Resource);

/// <summary>Host approval of one reviewed package. All optional capabilities default to denied.</summary>
internal sealed partial record Approval(PackageReview Review, CommandGrant[] Commands,
    int StorageBytes = 0, string Settings = "{}", [property: System.Text.Json.Serialization.JsonIgnore] Action<string>? Log = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Action<SandboxAudit>? Audit = null);

/// <summary>Host-side operation outcome. Payloads, URLs, credentials and query strings are excluded.</summary>
public sealed record SandboxAudit(string PluginId, string Operation, bool Succeeded);

/// <summary>Trusted paths supplied by the application. Keep package data outside trusted DLL discovery.</summary>
internal sealed record SandboxPaths(string Root, string TrustedPluginRoot, string? Dotnet = null)
{
    /// <summary>Optional host trust store. If configured, every start requires a pinned publisher signature.</summary>
    public Func<string, string, ECDsa?>? TrustedPublisher { get; init; }
}

/// <summary>Bounded package inspection and staging.</summary>
internal static class Packages
{
    internal static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 12, PropertyNameCaseInsensitive = true };
    internal static void Plain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Links are forbidden.");
    }

    internal static bool ValidName(string name) =>
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,119}\z") &&
        !name.EndsWith('.') && !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Inspect a host-controlled staging directory without executing its contents.</summary>
    public static PackageReview Inspect(string folder) => Inspect(folder, null);

    internal static PackageReview Inspect(string folder, string? copy)
    {
        Plain(folder);
        var files = Directory.EnumerateFileSystemEntries(folder).Take(65).Order(StringComparer.Ordinal).ToArray();
        if (files.Length > 64) throw new InvalidDataException();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        PackageManifest? manifest = null;
        long remaining = 32 * 1024 * 1024;
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            string name = Path.GetFileName(file);
            Plain(file);
            if (!ValidName(name) || !names.Add(name) || Directory.Exists(file))
                throw new InvalidDataException();
            using var stream = File.OpenRead(file);
            long size = stream.Length;
            if (size > remaining || (name == "plugin.json" && size > 16384)) throw new InvalidDataException();
            remaining -= size;
            byte[] data = new byte[size];
            stream.ReadExactly(data);
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            byte[] length = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(length, size);
            hash.AppendData(length);
            hash.AppendData(data);
            if (name == "plugin.json") manifest = JsonSerializer.Deserialize<PackageManifest>(data, Json);
            if (copy != null) File.WriteAllBytes(Path.Combine(copy, name), data);
        }
        if (manifest == null || !Regex.IsMatch(manifest.Id ?? "", @"\A[A-Za-z0-9][A-Za-z0-9.-]{0,90}\.Plugin\z") ||
            !ValidName(manifest.Id!) || !Version.TryParse(manifest.Version, out _) || string.IsNullOrWhiteSpace(manifest.EntryType) ||
            manifest.Requests == null || !names.Contains(manifest.Assembly))
            throw new InvalidDataException("plugin.json is missing or invalid. The ID must end in \".Plugin\" and match the name of the DLL.");
        return new(manifest, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>IDs that differ only in case share a folder on every platform.</summary>
    internal static string Folder(string id) => id.ToLowerInvariant();

    /// <summary>Store a reviewed snapshot and a separate approval file under the private host root.
    /// The host chooses which snapshot to activate. Recheck current policy before every start.</summary>
    public static string Install(SandboxPaths paths, string source, Approval approval)
    {
        string staged = Stage(paths, source, approval);
        try
        {
            string snapshot = Path.Combine(paths.Root, "packages", Folder(approval.Review.Manifest.Id), approval.Review.Digest);
            string state = Path.Combine(paths.Root, "state", Folder(approval.Review.Manifest.Id));
            Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
            Directory.CreateDirectory(state);
            if (!Directory.Exists(snapshot)) Directory.Move(staged, snapshot);
            if (Inspect(snapshot).Digest != approval.Review.Digest) throw new InvalidDataException("Installed content changed.");
            string temporary = Path.Combine(state, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(approval, Json));
            File.Move(temporary, Path.Combine(state, approval.Review.Digest + ".json"), true);
            return snapshot;
        }
        finally { if (Directory.Exists(staged)) Directory.Delete(staged, true); }
    }

    internal static string Stage(SandboxPaths paths, string source, Approval approval)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
        string trusted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.TrustedPluginRoot));
        static bool Contains(string a, string b) => Path.GetRelativePath(a, b).Split(Path.DirectorySeparatorChar)[0] != "..";
        if (Contains(root, trusted) || Contains(trusted, root) || Contains(trusted, Path.GetFullPath(source)))
            throw new InvalidDataException("Separate sandbox and trusted plugin directories are required.");
        foreach (var path in new[] { trusted, Path.GetFullPath(source) })
            for (DirectoryInfo? ancestor = new(path); ancestor != null; ancestor = ancestor.Parent)
                if (ancestor.Exists) Plain(ancestor.FullName);
        Directory.CreateDirectory(root);
        for (DirectoryInfo? d = new(root); d != null; d = d.Parent) Plain(d.FullName);
        string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var review = Inspect(source, folder);
            if (review.Digest != approval.Review.Digest || review.Manifest.Id != approval.Review.Manifest.Id)
                throw new InvalidDataException("The package differs from the approved one.");
            string[] granted = [.. approval.Commands.Select(c => c.Operation), .. approval.HttpRules.Select(r => r.Request),
                .. approval.StorageBytes > 0 ? ["storage"] : Array.Empty<string>()];
            var missing = granted.Except(review.Manifest.Requests, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                throw new InvalidDataException($"Access was granted that plugin.json doesn't request: {string.Join(", ", missing)}.");
            if (approval.StorageBytes is < 0 or > 16777216) throw new InvalidDataException("Storage is limited to 16 MiB.");
            if (paths.TrustedPublisher != null)
            {
                var proof = approval.Publisher ?? throw new InvalidDataException("A publisher signature is required.");
                using var key = paths.TrustedPublisher(review.Manifest.Id, proof.KeyId)
                    ?? throw new InvalidDataException("Publisher not approved for this plugin.");
                if (!key.VerifyHash(Convert.FromHexString(review.Digest), Convert.FromBase64String(proof.Signature),
                    DSASignatureFormat.Rfc3279DerSequence))
                    throw new InvalidDataException("Package signature rejected.");
            }
            return folder;
        }
        catch { Directory.Delete(folder, true); throw; }
    }
}
