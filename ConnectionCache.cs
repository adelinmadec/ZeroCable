using System;
using System.IO;
using System.Text.Json;

namespace ZeroCable
{
    internal sealed class CachedConnection
    {
        public string Ssid { get; set; }
        public string Pass { get; set; }
        public string Did { get; set; }
        public int Port { get; set; }
        public string Ip { get; set; }
        public string Name { get; set; }
    }

    internal static class ConnectionCache
    {
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroCable");
        private static readonly string FilePath = Path.Combine(Folder, "last_connection.json");
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static CachedConnection Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                string json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<CachedConnection>(json, Options);
            }
            catch
            {
                return null;
            }
        }

        public static void Save(CachedConnection connection)
        {
            if (connection == null || string.IsNullOrWhiteSpace(connection.Ssid) ||
                string.IsNullOrWhiteSpace(connection.Did) || string.IsNullOrWhiteSpace(connection.Ip) ||
                connection.Port < 1 || connection.Port > 65535)
                throw new ArgumentException("Informations de connexion incomplètes.", nameof(connection));

            Directory.CreateDirectory(Folder);
            string temporary = FilePath + ".tmp";
            string json = JsonSerializer.Serialize(connection, Options);
            File.WriteAllText(temporary, json);
            if (File.Exists(FilePath))
                File.Replace(temporary, FilePath, null);
            else
                File.Move(temporary, FilePath);
        }
    }
}
