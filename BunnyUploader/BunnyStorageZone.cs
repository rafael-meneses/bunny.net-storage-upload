namespace BunnyUploader
{
    public class BunnyStorageZone
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Password { get; set; } = "";
        public string? StorageHostname { get; set; }

        // A API devolve null quando não há pull zones vinculadas.
        public List<BunnyPullZone>? PullZones { get; set; }
    }
}
