using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ZeroCable
{
    /// <summary>
    /// Watches only newly created/renamed .zc files. Root paths are refreshed periodically,
    /// so removable disks, changed mount points and newly attached volumes are discovered.
    /// No directory is enumerated for existing .zc files.
    /// </summary>
    internal static class MarkerWatcher
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, FileSystemWatcher> Watchers =
            new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> Pending =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient Client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        private static readonly string RootRegistry = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZeroCable", "watched-volume-roots.txt");
        private static readonly System.Threading.Timer RefreshTimer;
        private static int _started;

        static MarkerWatcher()
        {
            RefreshTimer = new System.Threading.Timer(_ => RefreshRoots(), null,
                Timeout.Infinite, Timeout.Infinite);
        }

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            // Re-read the current volume/mount paths at every launch, not the old drive labels.
            RefreshRoots();
            // Detect disks plugged in later, mount-point changes and volumes that become ready.
            RefreshTimer.Change(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
        }

        private static void RefreshRoots()
        {
            try
            {
                var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        string root = Path.GetFullPath(drive.RootDirectory.FullName);
                        if (Directory.Exists(root)) current.Add(root);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine("[ZC] Volume not ready: " + ex.Message);
                    }
                }

                lock (Sync)
                {
                    // Remove watchers for volumes that disappeared or are no longer mounted.
                    foreach (string stale in Watchers.Keys.Where(x => !current.Contains(x)).ToList())
                    {
                        try { Watchers[stale].EnableRaisingEvents = false; Watchers[stale].Dispose(); }
                        catch { }
                        Watchers.Remove(stale);
                    }

                    // Add watchers for all current mount roots. Drive letters are not hard-coded.
                    foreach (string root in current)
                    {
                        if (Watchers.ContainsKey(root)) continue;
                        try
                        {
                            var watcher = new FileSystemWatcher(root, "*.zc")
                            {
                                IncludeSubdirectories = true,
                                NotifyFilter = NotifyFilters.FileName,
                                InternalBufferSize = 64 * 1024,
                                EnableRaisingEvents = false
                            };
                            watcher.Created += OnMarkerDetected;
                            watcher.Renamed += OnMarkerRenamed;
                            watcher.Error += (s, e) =>
                                System.Diagnostics.Debug.WriteLine("[ZC] Watcher error: " + e.GetException()?.Message);
                            watcher.EnableRaisingEvents = true;
                            Watchers.Add(root, watcher);
                            System.Diagnostics.Debug.WriteLine("[ZC] Watching root: " + root);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine("[ZC] Cannot watch " + root + ": " + ex.Message);
                        }
                    }
                }

                // Persist the discovered mount roots as installation/runtime configuration.
                // This is only a list of paths; it does not list or inspect existing files.
                try
                {
                    string folder = Path.GetDirectoryName(RootRegistry);
                    Directory.CreateDirectory(folder);
                    File.WriteAllLines(RootRegistry, current.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[ZC] Root registry: " + ex.Message); }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[ZC] Root refresh failed: " + ex.Message); }
        }

        private static void OnMarkerDetected(object sender, FileSystemEventArgs e) => Queue(e.FullPath);
        private static void OnMarkerRenamed(object sender, RenamedEventArgs e) => Queue(e.FullPath);

        private static void Queue(string path)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !path.EndsWith(".zc", StringComparison.OrdinalIgnoreCase) ||
                !Pending.TryAdd(path, 0)) return;

            _ = Task.Run(async () =>
            {
                try { await ProcessMarkerAsync(path).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[ZC] Marker processing failed: " + ex); }
                finally { Pending.TryRemove(path, out _); }
            });
        }

        private static async Task ProcessMarkerAsync(string markerPath)
        {
            string text = null;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    if (!File.Exists(markerPath)) return;
                    using (var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    using (var reader = new StreamReader(stream))
                        text = await reader.ReadToEndAsync().ConfigureAwait(false);
                    break;
                }
                catch (IOException) { await Task.Delay(200).ConfigureAwait(false); }
                catch (UnauthorizedAccessException) { await Task.Delay(200).ConfigureAwait(false); }
            }
            if (text == null) return;

            string destinationFolder = Path.GetDirectoryName(markerPath);
            if (string.IsNullOrWhiteSpace(destinationFolder) || !Directory.Exists(destinationFolder)) return;

            string tempMarker = Path.Combine(Path.GetTempPath(), "ZeroCable-" +
                Guid.NewGuid().ToString("N") + ".zc");
            try { File.Move(markerPath, tempMarker); }
            catch { return; }

            bool success = false;
            try
            {
                var urls = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim())
                    .Where(x => x.Length > 0 && !x.StartsWith("#", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal).ToList();
                if (urls.Count == 0) throw new InvalidDataException("Marqueur vide.");

                foreach (string value in urls)
                {
                    if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                        !IsAllowedLocalOrPrivateHost(uri))
                        throw new InvalidDataException("URL de téléchargement non autorisée.");

                    string fileName = Uri.UnescapeDataString(Path.GetFileName(uri.LocalPath));
                    if (string.IsNullOrWhiteSpace(fileName) || fileName == "/" || fileName == ".")
                        fileName = "ZeroCable-" + Guid.NewGuid().ToString("N") + ".bin";
                    string outputPath = GetNonExistingPath(destinationFolder, Path.GetFileName(fileName));

                    using (HttpResponseMessage response = await Client.GetAsync(
                        uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        string headerName = response.Content.Headers.ContentDisposition?.FileNameStar
                            ?? response.Content.Headers.ContentDisposition?.FileName;
                        if (!string.IsNullOrWhiteSpace(headerName))
                        {
                            string safeHeaderName = Path.GetFileName(headerName.Trim('"'));
                            if (!string.IsNullOrWhiteSpace(safeHeaderName))
                                outputPath = GetNonExistingPath(destinationFolder, safeHeaderName);
                        }

                        string partialPath = outputPath + ".zerocable-part";
                        try
                        {
                            using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                await input.CopyToAsync(output).ConfigureAwait(false);
                            File.Move(partialPath, outputPath);
                        }
                        finally { try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { } }
                    }
                }
                success = true;
            }
            finally
            {
                if (success) { try { File.Delete(tempMarker); } catch { } }
                else
                {
                    try { if (File.Exists(tempMarker) && !File.Exists(markerPath)) File.Move(tempMarker, markerPath); }
                    catch { /* Keep the failed marker in TEMP rather than deleting it. */ }
                }
            }
        }

        private static bool IsAllowedLocalOrPrivateHost(Uri uri)
        {
            if (IPAddress.TryParse(uri.Host, out IPAddress address))
                return IPAddress.IsLoopback(address) || IsPrivateAddress(address);
            try { return Dns.GetHostAddresses(uri.Host).Any(a => IPAddress.IsLoopback(a) || IsPrivateAddress(a)); }
            catch { return false; }
        }

        private static bool IsPrivateAddress(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || IPAddress.IsLoopback(address);
            return false;
        }

        private static string GetNonExistingPath(string folder, string fileName)
        {
            string safeName = Path.GetFileName(fileName);
            string candidate = Path.Combine(folder, safeName);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            string name = Path.GetFileNameWithoutExtension(safeName);
            string extension = Path.GetExtension(safeName);
            for (int i = 1; i < int.MaxValue; i++)
            {
                candidate = Path.Combine(folder, name + " (" + i + ")" + extension);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
            throw new IOException("Aucun nom de fichier disponible.");
        }
    }
}