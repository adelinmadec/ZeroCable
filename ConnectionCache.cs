using System;
using System.IO;
using System.Text.Json;

namespace ZeroCable
{
    /// <summary>
    /// Cache local du dernier téléphone jumelé. Le fichier reste dans LocalAppData
    /// et n'est jamais placé dans le dossier d'installation de ZeroCable.
    /// </summary>
    internal sealed class CachedConnection
    {
        public string Ssid { get; set; } = "";
        public string Password { get; set; } = "";
        public string Ip { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string Signature { get; set; } = "";
        public int Port { get; set; } = 8080;
        public string Name { get; set; } = "";
        public DateTime LastUsed { get; set; }
    }

    internal static class ConnectionCache
    {
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZeroCable", "last_connection.json");

        // webViewHost/webViewPort doivent être exactement l'adresse passée à
        // LoadPageAndWaitAsync (et donc réellement utilisée par WebView2).
        // Ne jamais enregistrer connection.Ip directement : elle peut encore
        // provenir du QR ou d'une découverte réseau antérieure.
        public static void Save(PhoneQrConnection connection, string webViewHost, int webViewPort)
        {
            if (connection == null || string.IsNullOrWhiteSpace(connection.Ssid) ||
                string.IsNullOrWhiteSpace(connection.DeviceId) ||
                !System.Net.IPAddress.TryParse(webViewHost, out System.Net.IPAddress parsedIp) ||
                parsedIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                webViewPort < 1 || webViewPort > 65535) return;

            try
            {
                string directory = Path.GetDirectoryName(FilePath);
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                var cached = new CachedConnection
                {
                    Ssid = connection.Ssid,
                    Password = connection.Password ?? "",
                    Ip = parsedIp.ToString(),
                    DeviceId = connection.DeviceId,
                    Signature = connection.Signature ?? connection.DeviceId,
                    Port = connection.Port > 0 && connection.Port <= 65535 ? connection.Port : 8080,
                    Name = connection.Name ?? "Téléphone",
                    LastUsed = DateTime.Now
                };
                string json = JsonSerializer.Serialize(cached, new JsonSerializerOptions { WriteIndented = true });
                string temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, json);
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(temporary, FilePath);
            }
            catch (Exception ex) { DebugLog("Cache sauvegarde : " + ex.Message); }
        }

        public static CachedConnection Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var cached = JsonSerializer.Deserialize<CachedConnection>(File.ReadAllText(FilePath));
                if (cached == null || string.IsNullOrWhiteSpace(cached.Ssid) ||
                    string.IsNullOrWhiteSpace(cached.DeviceId) ||
                    cached.Port < 1 || cached.Port > 65535) return null;
                return cached;
            }
            catch (Exception ex) { DebugLog("Cache lecture : " + ex.Message); return null; }
        }

        public static PhoneQrConnection ToConnection(CachedConnection cached)
        {
            if (cached == null) return null;
            return new PhoneQrConnection
            {
                Ssid = cached.Ssid,
                Password = cached.Password ?? "",
                Ip = cached.Ip,
                DeviceId = cached.DeviceId,
                Signature = string.IsNullOrWhiteSpace(cached.Signature) ? cached.DeviceId : cached.Signature,
                Port = cached.Port,
                Name = string.IsNullOrWhiteSpace(cached.Name) ? "Téléphone" : cached.Name
            };
        }

        public static void Clear()
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }

        private static void DebugLog(string message)
        {
            try { System.Diagnostics.Debug.WriteLine("[ZeroCable] " + message); } catch { }
        }
    }
}
