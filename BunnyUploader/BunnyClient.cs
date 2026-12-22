using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;

namespace BunnyUploader
{
    /// <summary>Acesso às APIs da Bunny. Toda resposta de erro vira exceção, após novas tentativas.</summary>
    public sealed class BunnyClient(string apiKey) : IDisposable
    {
        private const int MaxAttempts = 5;

        // https://bunny.net/docs/storage/limits (5 listagens e 30 deletes simultâneos por zona)
        private static readonly ParallelOptions ListOptions = new() { MaxDegreeOfParallelism = 4 };

        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
        private readonly string _apiUrl =
            (Environment.GetEnvironmentVariable("BUNNY_API_URL") ?? "https://api.bunny.net").TrimEnd('/');

        public async Task<BunnyStorageZone> GetStorageZoneAsync(string nameOrId)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{_apiUrl}/storagezone?page=0&perPage=1000&includeDeleted=false", apiKey);
            var zones = await response.Content.ReadFromJsonAsync<List<BunnyStorageZone>>() ?? [];

            return zones.FirstOrDefault(z => z.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase))
                ?? zones.FirstOrDefault(z => z.Id.ToString() == nameOrId)
                ?? throw new Exception($"Storage zone '{nameOrId}' not found.");
        }

        public async Task PurgePullZoneAsync(long id)
        {
            using var response = await SendAsync(HttpMethod.Post, $"{_apiUrl}/pullzone/{id}/purgeCache", apiKey,
                () => JsonContent.Create(new { }));
        }

        /// <summary>
        /// Lista recursivamente a partir de <paramref name="root"/>. As chaves são caminhos relativos à zona.
        /// Só entra nas subpastas aceitas por <paramref name="enterDirectory"/>.
        /// </summary>
        public async Task<(Dictionary<string, string?> Files, List<string> Directories)> ListAsync(
            BunnyStorageZone zone, string root, Func<string, bool> enterDirectory)
        {
            var files = new ConcurrentDictionary<string, string?>();
            var directories = new List<string>();
            List<string> pending = [root];

            while (pending.Count > 0)
            {
                var found = new ConcurrentBag<string>();
                await Parallel.ForEachAsync(pending, ListOptions, async (directory, _) =>
                {
                    using var response = await SendAsync(HttpMethod.Get, StorageUrl(zone, directory, isDirectory: true), zone.Password, allowNotFound: true);
                    if (response.StatusCode == HttpStatusCode.NotFound) return;

                    foreach (var item in await response.Content.ReadFromJsonAsync<List<BunnyStorageObject>>() ?? [])
                    {
                        var path = directory == "" ? item.ObjectName : $"{directory}/{item.ObjectName}";
                        if (!item.IsDirectory) files[path] = item.Checksum;
                        else if (enterDirectory(path)) found.Add(path);
                    }
                });

                pending = [.. found];
                directories.AddRange(pending);
            }

            return (new Dictionary<string, string?>(files), directories);
        }

        public async Task UploadAsync(BunnyStorageZone zone, string localFile, string path, string checksum)
        {
            using var response = await SendAsync(HttpMethod.Put, StorageUrl(zone, path), zone.Password, () =>
            {
                var content = new StreamContent(File.OpenRead(localFile));
                content.Headers.ContentType = new("application/octet-stream");
                return content;
            }, checksum: checksum);
        }

        public async Task DeleteAsync(BunnyStorageZone zone, string path, bool isDirectory = false)
        {
            // Um caminho vazio apagaria a zona inteira.
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Refusing to delete the storage zone root.");

            using var response = await SendAsync(HttpMethod.Delete, StorageUrl(zone, path, isDirectory), zone.Password, allowNotFound: true);
        }

        private static string StorageUrl(BunnyStorageZone zone, string path, bool isDirectory = false)
        {
            var host = string.IsNullOrEmpty(zone.StorageHostname) ? "storage.bunnycdn.com" : zone.StorageHostname;
            var baseUrl = host.Contains("://") ? host : $"https://{host}";
            // Escapa cada segmento: nomes com '#', '?' ou '%' quebrariam a URL.
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Prepend(zone.Name).Select(Uri.EscapeDataString);
            return $"{baseUrl}/{string.Join('/', segments)}{(isDirectory ? "/" : "")}";
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string accessKey,
            Func<HttpContent>? content = null, string? checksum = null, bool allowNotFound = false)
        {
            for (var attempt = 1; ; attempt++)
            {
                string error;
                var retry = true;
                try
                {
                    using var request = new HttpRequestMessage(method, url) { Content = content?.Invoke() };
                    request.Headers.Add("AccessKey", accessKey);
                    request.Headers.Add("Accept", "application/json");
                    if (checksum != null) request.Headers.Add("Checksum", checksum);

                    var response = await _http.SendAsync(request);
                    if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
                        return response;

                    var body = await response.Content.ReadAsStringAsync();
                    error = $"HTTP {(int)response.StatusCode} {body[..Math.Min(body.Length, 200)]}";
                    // 400 também é tentado de novo: é o que a Bunny devolve ao exceder a concorrência por operação.
                    retry = response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
                    response.Dispose();
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    error = ex.Message;
                }

                if (!retry || attempt == MaxAttempts) throw new Exception($"{method} {url}: {error}");
                await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1) + Random.Shared.Next(250)));
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
