using BunnyUploader;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

var uploadOptions = new ParallelOptions { MaxDegreeOfParallelism = 50 };
var deleteOptions = new ParallelOptions { MaxDegreeOfParallelism = 25 }; // limite da Bunny: 30 por zona

ConcurrentBag<string> uploaded = [], uploadFailed = [], deleted = [], deleteFailed = [];
var skipped = 0;

try
{
    return await RunAsync();
}
catch (Exception ex)
{
    LogError(ex.Message);
    return 1;
}
finally
{
    WriteOutputs();
}

async Task<int> RunAsync()
{
    var storageZone = RequiredInput("storage_zone");
    var apiKey = RequiredInput("api_key");
    var localPath = RequiredInput("local_path");
    var remotePath = NormalizeRemotePath(Input("remote_path"));
    var removeOldFiles = BoolInput("remove_old_files");
    var purgeAfterUpload = BoolInput("purge_after_upload");
    var dryRun = BoolInput("dry_run");

    // Caminho na zona -> arquivo local
    var local = FindLocalFiles(localPath, remotePath);
    Console.WriteLine($"Found {local.Count} local files");
    if (local.Count == 0)
        throw new Exception($"No files found in '{localPath}'. Nothing was changed in the storage zone.");

    using var bunny = new BunnyClient(apiKey);
    var zone = await bunny.GetStorageZoneAsync(storageZone);
    if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
        Console.WriteLine($"::add-mask::{zone.Password}");

    var localDirectories = local.Keys.SelectMany(Ancestors).ToHashSet();
    var remote = await bunny.ListAsync(zone, remotePath, d => removeOldFiles || localDirectories.Contains(d));
    Console.WriteLine($"Found {remote.Files.Count} remote files in {zone.Name}/{remotePath}");

    // Envia só o que é novo ou mudou
    var checksums = new ConcurrentDictionary<string, string>();
    await Parallel.ForEachAsync(local, async (file, ct) =>
    {
        await using var stream = File.OpenRead(file.Value);
        checksums[file.Key] = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    });
    var toUpload = local.Keys
        .Where(p => !string.Equals(remote.Files.GetValueOrDefault(p), checksums[p], StringComparison.OrdinalIgnoreCase))
        .ToList();
    skipped = local.Count - toUpload.Count;

    var oldFiles = removeOldFiles ? remote.Files.Keys.Where(p => !local.ContainsKey(p)).ToList() : [];
    var oldDirectories = removeOldFiles ? remote.Directories.Where(d => !localDirectories.Contains(d)).ToList() : [];

    if (dryRun)
    {
        foreach (var path in toUpload.Order()) Console.WriteLine($"[dry run] upload {path}");
        foreach (var path in oldFiles.Order()) Console.WriteLine($"[dry run] delete {path}");
        Console.WriteLine($"[dry run] {toUpload.Count} to upload, {skipped} unchanged, {oldFiles.Count} to delete. Nothing was changed.");
        return 0;
    }

    // Um arquivo antigo cujo nome colide com um novo (pasta x arquivo, ou só maiúsculas diferentes)
    // sai antes do envio; removê-lo depois poderia levar o novo junto.
    var localNames = local.Keys.Concat(localDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var localFileNames = local.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    bool Collides(string path) => localNames.Contains(path) || Ancestors(path).Any(localFileNames.Contains);

    await DeleteFilesAsync(bunny, zone, oldFiles.Where(Collides));
    await DeleteDirectoriesAsync(bunny, zone, oldDirectories.Where(localFileNames.Contains));
    if (!deleteFailed.IsEmpty) return 1;

    // Páginas HTML por último, para nunca apontarem para um arquivo que ainda não subiu
    foreach (var batch in toUpload.GroupBy(p => p.EndsWith(".html", StringComparison.OrdinalIgnoreCase)).OrderBy(g => g.Key))
    {
        await Parallel.ForEachAsync(batch, uploadOptions, async (path, _) =>
        {
            try
            {
                await bunny.UploadAsync(zone, local[path], path, checksums[path]);
                uploaded.Add(path);
            }
            catch (Exception ex)
            {
                uploadFailed.Add(path);
                LogError($"Failed to upload {path}: {ex.Message}");
            }
        });

        if (!uploadFailed.IsEmpty)
        {
            LogError($"{uploadFailed.Count} files failed to upload. Old files were kept and the cache was not purged.");
            return 1;
        }
    }
    Console.WriteLine($"Uploaded {uploaded.Count} files ({skipped} unchanged)");

    if (removeOldFiles)
    {
        await DeleteFilesAsync(bunny, zone, oldFiles.Where(p => !Collides(p)));
        if (deleteFailed.IsEmpty)
            await DeleteDirectoriesAsync(bunny, zone, oldDirectories.Where(d => !Collides(d)));
        Console.WriteLine($"Deleted {deleted.Count} old files");
    }

    if (purgeAfterUpload)
    {
        foreach (var pullZone in zone.PullZones ?? [])
        {
            await bunny.PurgePullZoneAsync(pullZone.Id);
            Console.WriteLine($"Purged the cache of pull zone {pullZone.Name}");
        }
    }

    return deleteFailed.IsEmpty ? 0 : 1;
}

async Task DeleteFilesAsync(BunnyClient bunny, BunnyStorageZone zone, IEnumerable<string> paths) =>
    await Parallel.ForEachAsync(paths, deleteOptions, async (path, _) =>
    {
        try
        {
            await bunny.DeleteAsync(zone, path);
            deleted.Add(path);
        }
        catch (Exception ex)
        {
            deleteFailed.Add(path);
            LogError($"Failed to delete {path}: {ex.Message}");
        }
    });

// As pastas já estão vazias aqui; sobrar uma não afeta o site, então a falha é só um aviso.
async Task DeleteDirectoriesAsync(BunnyClient bunny, BunnyStorageZone zone, IEnumerable<string> paths)
{
    foreach (var path in paths.OrderByDescending(p => p.Count(c => c == '/')))
    {
        try
        {
            await bunny.DeleteAsync(zone, path, isDirectory: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"::warning::Failed to delete empty directory {path}: {ex.Message}");
        }
    }
}

static Dictionary<string, string> FindLocalFiles(string localPath, string remotePath)
{
    var fullPath = Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? "./", localPath));
    string Remote(string relative) => $"{remotePath}/{relative.Replace(Path.DirectorySeparatorChar, '/')}".TrimStart('/');

    if (File.Exists(fullPath))
        return new() { [Remote(Path.GetFileName(fullPath))] = fullPath };
    if (!Directory.Exists(fullPath))
        throw new Exception($"The local path '{fullPath}' was not found.");

    return Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Remote(Path.GetRelativePath(fullPath, f)));
}

static IEnumerable<string> Ancestors(string path)
{
    for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
        yield return path[..i];
}

static string NormalizeRemotePath(string value)
{
    var segments = value.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(s => s != ".").ToList();
    if (segments.Contains("..")) throw new Exception("The 'remote_path' field cannot contain '..'.");
    return string.Join('/', segments);
}

static string Input(string name) => Environment.GetEnvironmentVariable($"INPUT_{name.ToUpperInvariant()}")?.Trim() ?? "";

static string RequiredInput(string name) =>
    Input(name) is { Length: > 0 } value ? value : throw new Exception($"The '{name}' field is required.");

static bool BoolInput(string name)
{
    var value = Input(name);
    if (value == "") return false;
    return bool.TryParse(value, out var result) ? result : throw new Exception($"The '{name}' field must be 'true' or 'false'.");
}

static void LogError(string message) =>
    Console.WriteLine($"::error::{message.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A")}");

void WriteOutputs()
{
    var outputFile = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
    if (string.IsNullOrEmpty(outputFile)) return;

    File.AppendAllLines(outputFile,
    [
        $"files_uploaded={uploaded.Count}",
        $"files_skipped={skipped}",
        $"files_deleted={deleted.Count}",
        $"files_failed_upload={uploadFailed.Count}",
        $"files_failed_delete={deleteFailed.Count}",
        $"uploaded_files_json={JsonSerializer.Serialize(uploaded.Order())}",
    ]);
}
