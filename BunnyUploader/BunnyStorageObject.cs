namespace BunnyUploader
{
    public class BunnyStorageObject
    {
        public string ObjectName { get; set; } = "";
        public bool IsDirectory { get; set; }

        // SHA256 em hexadecimal. A API devolve, mas não documenta; pode vir null.
        public string? Checksum { get; set; }
    }
}
