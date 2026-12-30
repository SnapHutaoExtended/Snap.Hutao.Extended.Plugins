using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Snap.Hutao.Extended.Plugins.PackageInspector;

/// <summary>
/// Read-only preflight for SDK2 .hutao packages that carry injected game
/// libraries. The official host repeats these checks when it installs a
/// package; this tool is for plugin authors and CI before distribution.
/// </summary>
internal static class Program
{
    private static readonly HashSet<string> KnownCapabilities = new(StringComparer.Ordinal)
    {
        "settings", "notifications", "navigation", "commands", "dialogs", "xaml", "game-libraries", "game-path",
    };

    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: Snap.Hutao.Extended.Plugins.PackageInspector <plugin.hutao>");
            return 2;
        }
        try
        {
            Inspect(Path.GetFullPath(args[0]));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("INVALID: " + error.Message);
            return 1;
        }
    }

    private static void Inspect(string path)
    {
        if (!File.Exists(path)) throw new InvalidDataException("Package does not exist.");
        if (!Path.GetExtension(path).Equals(".hutao", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Expected a .hutao archive.");
        using FileStream archiveStream = File.OpenRead(path);
        string packageHash = Convert.ToHexStringLower(SHA256.HashData(archiveStream));
        archiveStream.Position = 0;
        using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count is < 1 or > 4096) throw new InvalidDataException("Archive entry count is outside 1..4096.");
        Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/')) throw new InvalidDataException("Explicit directory entries are not needed: " + entry.FullName);
            if (string.IsNullOrWhiteSpace(entry.FullName) || entry.FullName.StartsWith('/') || entry.FullName.Contains('\\') ||
                entry.FullName.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOf(':') >= 0))
                throw new InvalidDataException("Unsafe archive path: " + entry.FullName);
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Duplicate archive path: " + entry.FullName);
        }
        if (!entries.Remove("manifest.json", out ZipArchiveEntry? meta)) throw new InvalidDataException("Root manifest.json is missing.");
        if (meta.Length > 256 * 1024) throw new InvalidDataException("Manifest exceeds 256 KiB.");
        using MemoryStream metadata = new();
        using (Stream stream = meta.Open()) stream.CopyTo(metadata);
        using JsonDocument document = JsonDocument.Parse(metadata.ToArray());
        JsonElement root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 2) throw new InvalidDataException("schemaVersion must be 2.");
        string id = root.GetProperty("id").GetString() ?? "", name = root.GetProperty("name").GetString() ?? "";
        JsonElement version = root.GetProperty("version");
        string versionText = $"{version.GetProperty("major").GetInt32()}.{version.GetProperty("minor").GetInt32()}.{version.GetProperty("patch").GetInt32()}";
        if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))) throw new InvalidDataException("Invalid plugin id.");
        if (name.Length is < 1 or > 128) throw new InvalidDataException("Invalid plugin name.");
        JsonElement api = root.GetProperty("api");
        if (api.GetProperty("major").GetUInt32() != 1 || api.GetProperty("minMinor").GetUInt32() != 0) throw new InvalidDataException("Only plugin API 1.0 is expected by this tool.");
        string hostText = root.GetProperty("minHostVersion").GetString() ?? "";
        if (!Version.TryParse(hostText, out Version? host) || host.Build < 0 || host.Revision != -1) throw new InvalidDataException("minHostVersion needs three components.");
        JsonElement runtime = root.GetProperty("runtime");
        string kind = runtime.GetProperty("kind").GetString() ?? "", architecture = runtime.GetProperty("architecture").GetString() ?? "", runtimeEntry = runtime.GetProperty("entry").GetString() ?? "";
        if (kind != "winrt-native" || architecture != "x64") throw new InvalidDataException("Runtime must be winrt-native/x64.");
        if (!runtimeEntry.StartsWith("bin/x64/", StringComparison.Ordinal) || !runtimeEntry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Entry must be bin/x64/*.dll.");
        string uiMode = root.GetProperty("ui").GetProperty("mode").GetString() ?? "";
        if (uiMode is not ("none" or "loose" or "programmatic" or "compiled")) throw new InvalidDataException("Unknown UI mode.");
        HashSet<string> capabilities = new(StringComparer.Ordinal);
        foreach (JsonElement item in root.GetProperty("capabilities").EnumerateArray())
        {
            string capability = item.GetString() ?? "";
            if (!KnownCapabilities.Contains(capability) || !capabilities.Add(capability)) throw new InvalidDataException("Unknown or duplicate capability: " + capability);
        }
        if (uiMode == "none" && capabilities.Contains("navigation")) throw new InvalidDataException("ui.mode none cannot request navigation.");
        List<string> libraries = [];
        if (root.TryGetProperty("gameLibraries", out JsonElement gameLibraries))
        {
            foreach (JsonElement item in gameLibraries.EnumerateArray())
            {
                string library = item.GetString() ?? "";
                if (!library.StartsWith("inject/", StringComparison.Ordinal) || library.LastIndexOf('/') != "inject".Length || !library.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Game library must be a top-level inject/*.dll path: " + library);
                if (libraries.Contains(library, StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("Duplicate game library: " + library);
                libraries.Add(library);
            }
        }
        if (libraries.Count > 16) throw new InvalidDataException("More than 16 game libraries.");
        if (capabilities.Contains("game-libraries") != (libraries.Count != 0)) throw new InvalidDataException("game-libraries capability and gameLibraries must appear together.");
        Dictionary<string, string> expected = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement file in root.GetProperty("files").EnumerateArray())
        {
            string relative = file.GetProperty("path").GetString() ?? "", hash = file.GetProperty("sha256").GetString() ?? "";
            if (relative == "manifest.json" || hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigitLower(c))) throw new InvalidDataException("Bad files[] row: " + relative);
            if (!expected.TryAdd(relative, hash)) throw new InvalidDataException("Duplicate files[] path: " + relative);
        }
        if (expected.Count != entries.Count) throw new InvalidDataException($"Manifest lists {expected.Count} files, archive contains {entries.Count} payload files.");
        long total = metadata.Length;
        foreach ((string relative, ZipArchiveEntry archiveEntry) in entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!expected.TryGetValue(relative, out string? wanted)) throw new InvalidDataException("Unlisted payload: " + relative);
            using Stream source = archiveEntry.Open();
            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using MemoryStream spool = new();
            byte[] buffer = new byte[65536];
            long length = 0;
            for (int read; (read = source.Read(buffer)) > 0;)
            {
                length += read;
                total += read;
                if (length > 256L * 1024 * 1024 || total > 512L * 1024 * 1024) throw new InvalidDataException("Expanded size limit exceeded.");
                hasher.AppendData(buffer, 0, read);
                bool native = relative.Equals(runtimeEntry, StringComparison.OrdinalIgnoreCase) || libraries.Contains(relative, StringComparer.OrdinalIgnoreCase);
                if (native) spool.Write(buffer, 0, read);
            }
            string actual = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (actual != wanted) throw new InvalidDataException("SHA-256 mismatch: " + relative);
            bool isNative = relative.Equals(runtimeEntry, StringComparison.OrdinalIgnoreCase) || libraries.Contains(relative, StringComparer.OrdinalIgnoreCase);
            if (isNative) ValidateNative(relative, spool);
        }
        foreach (string required in expected.Keys.Where(key => key.Equals(runtimeEntry, StringComparison.OrdinalIgnoreCase) || libraries.Contains(key, StringComparer.OrdinalIgnoreCase)))
            if (!entries.ContainsKey(required)) throw new InvalidDataException("Declared native library is absent: " + required);
        Console.WriteLine($"OK  {id} {versionText}");
        Console.WriteLine($"    package   {Path.GetFileName(path)} ({new FileInfo(path).Length:N0} bytes)");
        Console.WriteLine($"    sha256    {packageHash}");
        Console.WriteLine($"    host      >= {hostText}; UI {uiMode}; ABI {api.GetProperty("major").GetUInt32()}.{api.GetProperty("minMinor").GetUInt32()}");
        Console.WriteLine($"    manager   {runtimeEntry}");
        Console.WriteLine($"    settings  {string.Join(", ", capabilities.Order(StringComparer.Ordinal))}");
        Console.WriteLine($"    inject    {(libraries.Count == 0 ? "(none)" : string.Join(", ", libraries))}");
        Console.WriteLine($"    verified  {expected.Count} payload files");
    }

    private static void ValidateNative(string relative, MemoryStream spool)
    {
        spool.Position = 0;
        using PEReader reader = new(spool, PEStreamOptions.LeaveOpen);
        PEHeaders headers = reader.PEHeaders;
        if (headers.CoffHeader.Machine != Machine.Amd64 || (headers.CoffHeader.Characteristics & Characteristics.Dll) == 0)
            throw new InvalidDataException("Not an x64 DLL: " + relative);
        if (headers.PEHeader is null || headers.CorHeader is not null)
            throw new InvalidDataException("Expected native PE without a CLR header: " + relative);
    }
}
