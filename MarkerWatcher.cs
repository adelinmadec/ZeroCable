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
    /// Windows-only watcher for .zc drag-and-drop marker files.
    /// It never enumerates existing files: FileSystemWatcher starts listening first,
    /// then reacts only to newly created or renamed marker files.
    /// </summary>
    internal static class MarkerWatcher
    {
        private static readonly List<FileSystemWatcher> Watchers = new List<FileSystemWatcher>();
        private static readonly ConcurrentDictionary<string, byte> Pending =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient Client = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        private static int _started;

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || string.IsNullOrWhiteSpace(drive.RootDirectory.FullName))
                        continue;

                    var watcher = new FileSystemWatcher(drive.RootDirectory.FullName, "*.zc")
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

                    // Enable only after handlers are attached. No initial directory scan occurs.
                    watcher.EnableRaisingEvents = true;
                    Watchers.Add(watcher);
                    System.Diagnostics.Debug.WriteLine("[ZC] Watching new .zc files on " + drive.RootDirectory.FullName);
                }
                catch (Exception ex)
                {
                    // Protected/system volumes may reject recursive watching; keep other drives active.
                    System.Diagnostics.Debug.WriteLine("[ZC] Cannot watch drive: " + ex.Message);
                }
            }
        }

        private static void OnMarkerDetected(object sender, FileSystemEventArgs e) => Queue(e.FullPath);
        private static void OnMarkerRenamed(object sender, RenamedEventArgs e) => Queue(e.FullPath);

        private static void Queue(string path)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !path.EndsWith(".zc", StringComparison.OrdinalIgnoreCase) ||
                !Pending.TryAdd(path, 0))
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessMarkerAsync(path).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[ZC] Marker processing failed: " + ex);
                }
                finally
                {
                    Pending.TryRemove(path, out _);
                }
            });
        }

        private static async Task ProcessMarkerAsync(string markerPath)
        {
            // Wait until the browser/phone has finished writing the marker.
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
            if (string.IsNullOrWhiteSpace(destinationFolder) || !Directory.Exists(destinationFolder))
                return;

            // Move the marker out of the watched folder before processing, preventing repeat events.
            string tempMarker = Path.Combine(Path.GetTempPath(),
                "ZeroCable-" + Guid.NewGuid().ToString("N") + ".zc");
            try
            {
                File.Move(markerPath, tempMarker);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            bool success = false;
            try
            {
                var urls = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim())
                    .Where(x => x.Length > 0 && !x.StartsWith("#", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (urls.Count == 0) return;

                foreach (string value in urls)
                {
                    if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                        !IsAllowedLocalOrPrivateHost(uri))
                        throw new InvalidDataException("URL de téléchargement non autorisée dans le marqueur.");

                    string fileName = Uri.UnescapeDataString(Path.GetFileName(uri.LocalPath));
                    if (string.IsNullOrWhiteSpace(fileName) || fileName == "/" || fileName == ".")
                        fileName = "ZeroCable-" + Guid.NewGuid().ToString("N") + ".bin";
                    fileName = Path.GetFileName(fileName);
                    string outputPath = GetNonExistingPath(destinationFolder, fileName);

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
                            {
                                string proposed = Path.Combine(destinationFolder, safeHeaderName);
                                outputPath = GetNonExistingPath(destinationFolder, safeHeaderName);
                            }
                        }

                        string partialPath = outputPath + ".zerocable-part";
                        try
                        {
                            using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                await input.CopyToAsync(output).ConfigureAwait(false);
                            File.Move(partialPath, outputPath);
                        }
                        finally
                        {
                            try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { }
                        }
                    }
                }

                success = true;
                System.Diagnostics.Debug.WriteLine("[ZC] Marker processed: " + markerPath);
            }
            finally
            {
                if (success)
                {
                    try { File.Delete(tempMarker); } catch { }
                }
                else
                {
                    // Preserve the marker for retry/manual recovery; never lose a failed transfer.
                    try
                    {
                        if (File.Exists(tempMarker) && !File.Exists(markerPath))
                            File.Move(tempMarker, markerPath);
                    }
                    catch { /* Keep the marker safely in %TEMP% if the original folder is unavailable. */ }
                }
            }
        }

        private static bool IsAllowedLocalOrPrivateHost(Uri uri)
        {
            if (IPAddress.TryParse(uri.Host, out IPAddress address))
                return IPAddress.IsLoopback(address) || IsPrivateAddress(address);

            try
            {
                return Dns.GetHostAddresses(uri.Host).Any(a =>
                    IPAddress.IsLoopback(a) || IsPrivateAddress(a));
            }
            catch { return false; }
        }

        private static bool IsPrivateAddress(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10 ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168) ||
                    (b[0] == 169 && b[1] == 254);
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
            throw new IOException("Impossible de trouver un nom de fichier disponible.");
        }
    }
}