using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

if (args.Length is not (1 or 2 or 3)) throw new ArgumentException("Usage: ArtifactCheck DLL [expected-assembly-version] [expected-jellyfin-abi]");
using var file = File.OpenRead(args[0]);
using var pe = new PEReader(file);
var reader = pe.GetMetadataReader();
var assembly = reader.GetAssemblyDefinition();
var name = reader.GetString(assembly.Name);
var version = assembly.Version.ToString();
var fileVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.GetFullPath(args[0])).FileVersion;
if (args.Length >= 2 && version != args[1]) throw new InvalidDataException("Assembly version mismatch");
if (name == "ScopedImport" && fileVersion != version) throw new InvalidDataException("File version mismatch");
var resources = reader.ManifestResources.Select(h => reader.GetString(reader.GetManifestResource(h).Name)).Order().ToArray();
if (name == "ScopedImport" && !resources.SequenceEqual(new[] { "ScopedImport.app.html", "ScopedImport.import.html" }))
    throw new InvalidDataException("Embedded pages are missing or renamed");
var references = reader.AssemblyReferences.Select(h => {
    var a = reader.GetAssemblyReference(h);
    return new { name = reader.GetString(a.Name), version = a.Version.ToString() };
}).ToArray();
if (name == "ScopedImport" && references.Where(a => a.name.StartsWith("MediaBrowser.") || a.name == "Jellyfin.Data" || a.name == "Emby.Naming")
    .Any(a => a.version != (args.Length == 3 ? args[2] : "10.11.11.0"))) throw new InvalidDataException("Unexpected Jellyfin ABI");
var debugPaths = pe.ReadDebugDirectory().Where(d => d.Type == DebugDirectoryEntryType.CodeView)
    .Select(d => pe.ReadCodeViewDebugDirectoryData(d).Path).ToArray();
if (debugPaths.Any(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"^[A-Za-z]:[\\/]|^\\\\")))
    throw new InvalidDataException("Private absolute path in PE debug metadata; configure PathMap");
Console.WriteLine(JsonSerializer.Serialize(new { name, version, fileVersion, resources, references, debugPaths,
    sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[0]))).ToLowerInvariant() }));
