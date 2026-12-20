using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;
using System.Diagnostics;
using System.Collections.Generic;
using System.Net.Http;
using System.IO.Compression;
using System.Text;
using System.Linq;
using System.Text.Json;
using QRCoder;

namespace ZeroCable
{
    static class Program
    {
        static Form _form;
        static WebView2 _web;
        static Label _status;
        static Panel _loadingPanel;
        static ComboBox _manualIpBox;
        static Button _manualConnectBtn;
        static Button _scanPhoneQrBtn;
        static Button _pcHotspotModeBtn;
        static Button _refreshPcQrBtn;
        static bool _pcHotspotMode = false;
        static Button _retryBtn;
        static int _connectedPort = 8080;

        static volatile bool _isSearching = false;
        // Un seul client HTTP réutilisé évite de créer des sockets à chaque IP testée.
        static readonly HttpClient _discoveryHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(900)
        };
        static string _configFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroCable_IPs.txt");
        static string _deviceRegistryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroCable", "phone_devices.json");
        static readonly string _webViewSessionFolder = Path.Combine(Path.GetTempPath(), "ZeroCable", "Session_" + Guid.NewGuid().ToString("N"));

        sealed class PhoneDeviceRecord
        {
            public string DeviceId { get; set; }
            public string Signature { get; set; }
            public string Name { get; set; }
            public DateTime FirstSeenUtc { get; set; }
            public DateTime LastSeenUtc { get; set; }
            public List<string> Addresses { get; set; } = new List<string>();
        }
        static string _downloadFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ZeroCable");
        static string _lastSaveDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        static Panel _downloadPanel;
        static ListBox _downloadList;
        static Button _btnOpenFolder;
        static bool _isDownloadPanelOpen = false;
        static TcpListener _registrationListener;
        static PictureBox _qrPicture;
        static PictureBox _brandLogo;
        static System.Windows.Forms.Timer _logoSweepTimer;
        static float _logoSweepX = -120f;
        static Label _qrInfo;
        static Panel _qrPanel;
        static System.Windows.Forms.Timer _qrFallbackTimer;
        static UdpClient _udpListener;
        static volatile bool _registrationRunning = false;
        static int _connectionClaimed = 0;
        static System.Windows.Forms.Timer _knownPhoneReconnectTimer;
        static int _reconnectCheckRunning = 0;
        // Vrai uniquement après le chargement réussi de la page du téléphone.
        static volatile bool _phonePageConnected = false;
        // Empêche plusieurs sources de découverte de lancer la même navigation.
        static string _pendingNavigationUrl = "";
        // Jeton de session renouvelé à chaque lancement : le QR d’une ancienne session devient invalide.
        static readonly string _pairingToken = Guid.NewGuid().ToString("N");
        // QR du téléphone : identité attendue pendant la résolution UDP de son IP actuelle.
        static readonly object _phoneDiscoveryLock = new object();
        static string _expectedPhoneDeviceId = "";
        static TaskCompletionSource<string> _phoneDiscoverySource;

        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(_downloadFolder);
            BuildUI();
            SetupPcQr();
            StartPhoneRegistrationListener();
            StartUdpDiscoveryListener();
            _qrFallbackTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            _qrFallbackTimer.Tick += (sender, args) =>
            {
                _qrFallbackTimer.Stop();
                if (Volatile.Read(ref _connectionClaimed) == 0 && _qrPanel != null && _pcHotspotMode)
                {
                    _qrPanel.Visible = true;
                    _qrPanel.BringToFront();
                    _qrInfo.Text = "En mode PC hotspot : connectez le téléphone au Wi-Fi du PC, puis scannez ce QR.";
                }
            };
            _qrFallbackTimer.Start();
            // Démarrer la découverte seulement après la création effective du handle WinForms.
            // Sinon BeginInvoke peut échouer au démarrage et empêcher la connexion automatique.
            // La découverte démarre après l'initialisation de WebView2 (voir Form.Load).
            // Cela évite de détecter le téléphone puis d'attendre jusqu'à 10 s que le navigateur soit prêt.
            _form.FormClosing += (sender, args) => { try { _logoSweepTimer?.Stop(); _logoSweepTimer?.Dispose(); } catch { } StopNetworkListeners(); };
            _form.FormClosed += (sender, args) => CleanupSessionData();
            Application.Run(_form);
        }

        // Génère le QR contenant l'adresse IPv4 du PC.
        static void SetupPcQr()
        {
            string ip = GetPcLanIp();
            if (string.IsNullOrEmpty(ip))
            {
                _qrInfo.Text = _pcHotspotMode
                    ? "Hotspot PC non détecté. Activez-le dans Windows, puis cliquez sur Actualiser le QR."
                    : "Le QR du PC sera utilisé uniquement en mode inversé.";
                return;
            }

            try
            {
                string payload = $"ZEROCABLE://{ip}:8888?token={_pairingToken}";
                using (var generator = new QRCodeGenerator())
                using (var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q))
                {
                    var png = new PngByteQRCode(data);
                    using (var stream = new MemoryStream(png.GetGraphic(8)))
                    using (var image = Image.FromStream(stream))
                        _qrPicture.Image = new Bitmap(image);
                }
                _qrInfo.Text = $"PC : {ip}:8888\nScannez ce QR depuis ZeroCable Android.";
            }
            catch (Exception ex)
            {
                _qrInfo.Text = "Erreur QR : " + ex.Message;
            }
        }

        static string GetPcLanIp()
        {
            var candidates = new List<(int Priority, string Address)>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    string adapter = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    int priority =
                        adapter.Contains("wi-fi direct") || adapter.Contains("wifi direct") ||
                        adapter.Contains("microsoft hosted network") ? 0 :
                        adapter.Contains("local area connection*") ? 1 :
                        ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 2 : 3;

                    foreach (UnicastIPAddressInformation info in ni.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress address = info.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) continue;
                        byte[] bytes = address.GetAddressBytes();
                        bool privateIp = bytes[0] == 10 ||
                            (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                            (bytes[0] == 192 && bytes[1] == 168);
                        if (privateIp) candidates.Add((priority, address.ToString()));
                    }
                }
                catch { }
            }
            return candidates.OrderBy(x => x.Priority).Select(x => x.Address).FirstOrDefault();
        }

        // Serveur HTTP minimal sur TCP : évite les réservations URLACL/admin de HttpListener.
        static void StartPhoneRegistrationListener()
        {
            try
            {
                _registrationListener = new TcpListener(IPAddress.Any, 8888);
                _registrationListener.Start();
                _registrationRunning = true;
                Task.Run(async () =>
                {
                    while (_registrationRunning)
                    {
                        TcpClient client = null;
                        try
                        {
                            client = await _registrationListener.AcceptTcpClientAsync();
                            _ = Task.Run(() => HandlePhoneRegistration(client));
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { if (!_registrationRunning) break; }
                    }
                });
            }
            catch (Exception ex)
            {
                _qrInfo.Text = "Port 8888 indisponible : " + ex.Message;
            }
        }

        // Découverte UDP : le téléphone annonce son serveur HTTP sans scan QR.
        // UDP et TCP peuvent partager le port 8888 car ils utilisent des protocoles distincts.
        // Découverte UDP sécurisée : le téléphone annonce son serveur HTTP
        // avec le jeton de la session actuellement affichée dans le QR.
        static void StartUdpDiscoveryListener()
        {
            try
            {
                _udpListener = new UdpClient(new IPEndPoint(IPAddress.Any, 8888));
                Task.Run(async () =>
                {
                    while (_udpListener != null)
                    {
                        try
                        {
                            UdpReceiveResult packet = await _udpListener.ReceiveAsync();
                            string message = Encoding.UTF8.GetString(packet.Buffer);
                            if (!message.StartsWith("ZEROCABLE_DISCOVER|", StringComparison.Ordinal)) continue;

                            // Format : ZEROCABLE_DISCOVER|<url>|<name>|<profileImg>|<pcToken>|<deviceId>
                            string[] parts = message.Split('|');
                            if (parts.Length < 5) continue;

                            string rawUrl = parts[1].Trim();
                            string phoneName = string.IsNullOrWhiteSpace(parts[2]) ? "Téléphone" : parts[2].Trim();
                            string token = parts[4].Trim();
                            string deviceId = parts.Length >= 6 ? parts[5].Trim() : "";

                            bool validToken = !string.IsNullOrEmpty(token) &&
                                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                    Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_pairingToken));

                            // En mode QR téléphone, l'identité demandée remplace le jeton de session :
                            // le beacon n'est accepté que s'il correspond exactement au did scanné.
                            TaskCompletionSource<string> pendingSource = null;
                            bool matchingQrDevice = false;
                            lock (_phoneDiscoveryLock)
                            {
                                matchingQrDevice = !string.IsNullOrWhiteSpace(_expectedPhoneDeviceId) &&
                                    string.Equals(_expectedPhoneDeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                                if (matchingQrDevice) pendingSource = _phoneDiscoverySource;
                            }

                            // Le token du QR PC est temporaire et change à chaque lancement.
                            // Pour un téléphone déjà jumelé, seule son identité persistante compte.
                            // Son IP et les paramètres du hotspot peuvent changer à chaque session.
                            bool matchingKnownDevice = IsKnownPhoneDevice(deviceId);

                            if (!validToken && !matchingQrDevice && !matchingKnownDevice)
                            {
                                Debug.WriteLine($"[SKIP] Beacon UDP non associé à la session ni au QR depuis {packet.RemoteEndPoint.Address}");
                                continue;
                            }

                            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri uri) ||
                                uri.Scheme != Uri.UriSchemeHttp ||
                                !IPAddress.TryParse(uri.Host, out IPAddress phoneIp) ||
                                !IsPrivateIPv4(phoneIp) || uri.Port < 1 || uri.Port > 65535)
                                continue;

                            if (matchingQrDevice && pendingSource != null)
                            {
                                // Vérifie que l'adresse annoncée est bien sur le réseau local
                                // d'où provient le beacon, puis réveille le scanner QR.
                                if (phoneIp.Equals(packet.RemoteEndPoint.Address))
                                    pendingSource.TrySetResult(uri.ToString());
                                else
                                    Debug.WriteLine($"[SKIP] IP du beacon différente de sa source : {uri.Host} / {packet.RemoteEndPoint.Address}");
                                continue;
                            }

                            if (Interlocked.CompareExchange(ref _connectionClaimed, 1, 0) != 0) continue;

                            Debug.WriteLine($"[AUTO] Beacon valide : {phoneName} → {uri}");
                            _form.BeginInvoke(new Action(() =>
                            {
                                _status.Text = $"Connexion automatique : {phoneName}";
                                _status.ForeColor = Color.LimeGreen;
                                SaveIpToMemory(phoneIp.ToString(), uri.Port);
                                SavePhoneIdentity(deviceId, deviceId, phoneName, phoneIp.ToString(), uri.Port);
                                LoadPage(phoneIp.ToString(), uri.Port);
                            }));
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { if (_udpListener == null) break; }
                        catch (Exception ex) { Debug.WriteLine("UDP discovery: " + ex.Message); }
                    }
                });
            }
            catch (Exception ex)
            {
                _qrInfo.Text = "Découverte UDP indisponible : " + ex.Message;
            }
        }

        internal static async Task<string> FindPhoneByDeviceIdAsync(string deviceId, int timeoutSeconds = 30)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            deviceId = deviceId.Trim();

            // QR : ne jamais réutiliser une ancienne IP. Attendre le beacon UDP
            // associé à l'identifiant exact du téléphone scanné.
            TaskCompletionSource<string> source =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_phoneDiscoveryLock)
            {
                _expectedPhoneDeviceId = deviceId;
                _phoneDiscoverySource = source;
            }

            try
            {
                Task completed = await Task.WhenAny(
                    source.Task,
                    Task.Delay(TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds)))
                ).ConfigureAwait(false);
                return completed == source.Task ? await source.Task.ConfigureAwait(false) : null;
            }
            finally
            {
                lock (_phoneDiscoveryLock)
                {
                    if (ReferenceEquals(_phoneDiscoverySource, source))
                    {
                        _phoneDiscoverySource = null;
                        _expectedPhoneDeviceId = "";
                    }
                }
            }
        }

        // Repli réseau pour les QR récents : certaines versions Android ou certains pare-feu
        // bloquent le beacon UDP 8888. Après la connexion au SSID du QR, rechercher le
        // serveur HTTP ZeroCable sur le sous-réseau Wi-Fi réellement connecté.
        internal static async Task<string> FindPhoneOnCurrentWifiAsync(int port = 8080, int timeoutSeconds = 15)
        {
            var wifiNetworks = new List<(string Prefix, List<string> Gateways)>();
            var otherPrivateNetworks = new List<string>();
            var ownAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var properties = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation info in properties.UnicastAddresses)
                    {
                        IPAddress address = info.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork || !IsPrivateIPv4(address)) continue;
                        byte[] b = address.GetAddressBytes();
                        if (b[3] == 0 || b[3] == 255) continue;
                        ownAddresses.Add(address.ToString());
                        string prefix = $"{b[0]}.{b[1]}.{b[2]}";
                        if (!otherPrivateNetworks.Contains(prefix)) otherPrivateNetworks.Add(prefix);
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        {
                            var entry = wifiNetworks.FirstOrDefault(x => x.Prefix == prefix);
                            if (entry.Prefix == null)
                            {
                                entry = (prefix, new List<string>());
                                wifiNetworks.Add(entry);
                            }
                            foreach (GatewayIPAddressInformation gateway in properties.GatewayAddresses)
                                if (gateway.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivateIPv4(gateway.Address) &&
                                    !entry.Gateways.Contains(gateway.Address.ToString()))
                                    entry.Gateways.Add(gateway.Address.ToString());
                        }
                    }
                }
                catch (Exception ex) { Debug.WriteLine("[QR-FALLBACK] Interface : " + ex.Message); }
            }

            // Priorité aux interfaces Wi-Fi. Repli sur les autres interfaces privées
            // uniquement si Windows ne fournit pas de type Wireless80211.
            var prefixes = wifiNetworks.Count > 0
                ? wifiNetworks.Select(x => x.Prefix).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : otherPrivateNetworks;
            var candidates = new List<string>();
            foreach (var network in wifiNetworks)
                foreach (string gateway in network.Gateways)
                    if (!ownAddresses.Contains(gateway) && !candidates.Contains(gateway)) candidates.Add(gateway);
            foreach (string prefix in prefixes)
                for (int host = 1; host <= 254; host++)
                {
                    string candidate = prefix + "." + host;
                    if (!ownAddresses.Contains(candidate) && !candidates.Contains(candidate)) candidates.Add(candidate);
                }

            if (candidates.Count == 0) return null;
            Debug.WriteLine($"[QR-FALLBACK] Scan de {candidates.Count} adresses sur le Wi-Fi, port {port}.");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(5, timeoutSeconds))))
            {
                string found = null;
                try
                {
                    await Parallel.ForEachAsync(candidates,
                        new ParallelOptions { MaxDegreeOfParallelism = 48, CancellationToken = timeout.Token },
                        async (candidate, token) =>
                        {
                            if (Volatile.Read(ref found) != null) return;
                            bool available = await Task.Run(() => CheckIp(candidate, port), token).ConfigureAwait(false);
                            if (available && Interlocked.CompareExchange(ref found, candidate, null) == null)
                            {
                                Debug.WriteLine("[QR-FALLBACK] Serveur ZeroCable trouvé : " + candidate);
                                timeout.Cancel();
                            }
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                return found == null ? null : $"http://{found}:{port}/";
            }
        }

        static void CleanupSessionData()
        {
            // Conserver le jumelage entre les lancements.
            // Seul le profil WebView temporaire propre à cette session est supprimé.
            // Les anciennes IP sont des indices historiques, jamais une identité fiable.
            try
            {
                _web?.Dispose();
                if (Directory.Exists(_webViewSessionFolder))
                    Directory.Delete(_webViewSessionFolder, true);
            }
            catch (Exception ex) { Debug.WriteLine("[CLEANUP] Profil temporaire conservé jusqu'au prochain démarrage : " + ex.Message); }
        }

        static void StopNetworkListeners()
        {
            try { _qrFallbackTimer?.Stop(); _qrFallbackTimer?.Dispose(); } catch { }
            try { _knownPhoneReconnectTimer?.Stop(); _knownPhoneReconnectTimer?.Dispose(); } catch { }
            try { _registrationRunning = false; _registrationListener?.Stop(); } catch { }
            try { _udpListener?.Close(); _udpListener = null; } catch { }
        }

        static async Task HandlePhoneRegistration(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    using (NetworkStream stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                    {
                        string requestLine = await reader.ReadLineAsync();
                        string line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync())) { }
                        string status = "400 Bad Request";
                        string body = "Bad Request";

                        if (!string.IsNullOrEmpty(requestLine) &&
                            requestLine.StartsWith("GET /register?", StringComparison.OrdinalIgnoreCase))
                        {
                            string target = requestLine.Split(' ')[1];
                            var uri = new Uri("http://localhost" + target);
                            string phoneIp = uri.Query.TrimStart('?').Split('&')
                                .Select(x => x.Split('='))
                                .Where(x => x.Length == 2 && Uri.UnescapeDataString(x[0]) == "ip")
                                .Select(x => Uri.UnescapeDataString(x[1])).FirstOrDefault();
                            string portText = uri.Query.TrimStart('?').Split('&')
                                .Select(x => x.Split('='))
                                .Where(x => x.Length == 2 && Uri.UnescapeDataString(x[0]) == "port")
                                .Select(x => Uri.UnescapeDataString(x[1])).FirstOrDefault() ?? "8080";
                            string name = uri.Query.TrimStart('?').Split('&')
                                .Select(x => x.Split('='))
                                .Where(x => x.Length == 2 && Uri.UnescapeDataString(x[0]) == "name")
                                .Select(x => Uri.UnescapeDataString(x[1])).FirstOrDefault() ?? "Téléphone";
                            string token = GetQueryValue(uri, "token");
                            string deviceId = GetQueryValue(uri, "deviceId");
                            string signature = GetQueryValue(uri, "signature");

                            // Le téléphone doit renvoyer le jeton présent dans le QR actuellement affiché.
                            bool validToken = !string.IsNullOrEmpty(token) &&
                                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                    Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_pairingToken));

                            if (validToken && !string.IsNullOrWhiteSpace(deviceId) && deviceId.Length <= 128 && IPAddress.TryParse(phoneIp, out IPAddress parsedIp) &&
                                int.TryParse(portText, out int phonePort) && phonePort > 0 && phonePort <= 65535 &&
                                IsPrivateIPv4(parsedIp))
                            {
                                status = "200 OK";
                                body = "OK";
                                _form.BeginInvoke(new Action(() =>
                                {
                                    SaveIpToMemory(phoneIp, phonePort);
                                    SavePhoneIdentity(deviceId, signature, name, phoneIp, phonePort);
                                    _status.Text = $"Téléphone {name} détecté : {phoneIp}:{phonePort}";
                                    _status.ForeColor = Color.LimeGreen;
                                    LoadPage(phoneIp, phonePort);
                                }));
                            }
                        }

                        byte[] response = Encoding.UTF8.GetBytes(
                            $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                        await stream.WriteAsync(response, 0, response.Length);
                    }
                }
                catch { }
            }
        }

        static string GetQueryValue(Uri uri, string key)
        {
            return uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split(new[] { '=' }, 2))
                .Where(x => x.Length == 2 && Uri.UnescapeDataString(x[0]) == key)
                .Select(x => Uri.UnescapeDataString(x[1].Replace("+", " "))).FirstOrDefault();
        }

        // Vérifie uniquement l'identité persistante du téléphone.
        // Ne jamais identifier un téléphone par son ancienne IP, son SSID ou son token de session.
        static bool IsKnownPhoneDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 128) return false;
            try
            {
                if (!File.Exists(_deviceRegistryFile)) return false;
                List<PhoneDeviceRecord> devices =
                    JsonSerializer.Deserialize<List<PhoneDeviceRecord>>(File.ReadAllText(_deviceRegistryFile))
                    ?? new List<PhoneDeviceRecord>();
                return devices.Any(x =>
                    string.Equals(x.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(x.Signature, deviceId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Lecture identité téléphone : " + ex.Message);
                return false;
            }
        }

        // Registre permanent : une identité stable par téléphone et toutes ses adresses IP observées.
        // Android doit générer DeviceId une seule fois et le conserver dans son stockage privé.
        static void SavePhoneIdentity(string deviceId, string signature, string name, string host, int port)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 128 ||
                    !IPAddress.TryParse(host, out IPAddress ip) || !IsPrivateIPv4(ip) ||
                    port < 1 || port > 65535) return;

                Directory.CreateDirectory(Path.GetDirectoryName(_deviceRegistryFile));
                List<PhoneDeviceRecord> devices = File.Exists(_deviceRegistryFile)
                    ? JsonSerializer.Deserialize<List<PhoneDeviceRecord>>(File.ReadAllText(_deviceRegistryFile)) ?? new List<PhoneDeviceRecord>()
                    : new List<PhoneDeviceRecord>();

                var device = devices.FirstOrDefault(x => string.Equals(x.DeviceId, deviceId, StringComparison.Ordinal));
                if (device == null)
                {
                    device = new PhoneDeviceRecord { DeviceId = deviceId, FirstSeenUtc = DateTime.UtcNow };
                    devices.Add(device);
                }

                device.Signature = string.IsNullOrWhiteSpace(signature) ? deviceId : signature;
                if (!string.IsNullOrWhiteSpace(name)) device.Name = name.Trim();
                device.LastSeenUtc = DateTime.UtcNow;
                device.Addresses ??= new List<string>();
                string address = host + ":" + port;
                device.Addresses.RemoveAll(x => string.Equals(x, address, StringComparison.OrdinalIgnoreCase));
                device.Addresses.Add(address);
                File.WriteAllText(_deviceRegistryFile, JsonSerializer.Serialize(devices, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Debug.WriteLine("Device registry: " + ex.Message); }
        }

        static bool IsPrivateIPv4(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        static void DrawLogoLightSweep(Graphics graphics, Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;

            float x = _logoSweepX;
            PointF[] beam = {
                new PointF(x - 34f, 0f),
                new PointF(x + 8f, 0f),
                new PointF(x + 104f, bounds.Height),
                new PointF(x + 62f, bounds.Height)
            };
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(beam);
                using (var glow = new PathGradientBrush(path))
                {
                    glow.CenterColor = Color.FromArgb(72, 130, 245, 255);
                    glow.SurroundColors = new[] { Color.FromArgb(0, 0, 210, 255) };
                    graphics.FillPath(glow, path);
                }
            }

            using (var pen = new Pen(Color.FromArgb(145, 190, 250, 255), 2.2f))
                graphics.DrawLine(pen, x + 2f, 0f, x + 98f, bounds.Height);
            using (var pen = new Pen(Color.FromArgb(70, 0, 220, 255), 7f))
                graphics.DrawLine(pen, x - 3f, 0f, x + 93f, bounds.Height);
        }

        static void DrawNebulaBackground(object sender, PaintEventArgs e)
        {
            Rectangle bounds = ((Control)sender).ClientRectangle;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var baseBrush = new LinearGradientBrush(bounds,
                Color.FromArgb(4, 8, 23), Color.FromArgb(18, 22, 58), 42f))
                g.FillRectangle(baseBrush, bounds);

            // Soft cyan and violet nebula blooms.
            void Bloom(float cx, float cy, float radius, Color center)
            {
                using (var path = new GraphicsPath())
                {
                    path.AddEllipse(cx - radius, cy - radius, radius * 2f, radius * 2f);
                    using (var glow = new PathGradientBrush(path))
                    {
                        glow.CenterColor = center;
                        glow.SurroundColors = new[] { Color.FromArgb(0, center.R, center.G, center.B) };
                        g.FillPath(glow, path);
                    }
                }
            }
            Bloom(bounds.Width * .16f, bounds.Height * .22f, Math.Max(150, bounds.Width * .30f), Color.FromArgb(38, 0, 165, 255));
            Bloom(bounds.Width * .88f, bounds.Height * .78f, Math.Max(170, bounds.Width * .33f), Color.FromArgb(32, 125, 65, 255));
            Bloom(bounds.Width * .52f, bounds.Height * .48f, Math.Max(100, bounds.Width * .18f), Color.FromArgb(18, 0, 225, 235));

            // Fine technical grid.
            using (var gridPen = new Pen(Color.FromArgb(18, 65, 135, 205), 1f))
            {
                for (int x = 0; x < bounds.Width; x += 38) g.DrawLine(gridPen, x, 0, x, bounds.Height);
                for (int y = 0; y < bounds.Height; y += 38) g.DrawLine(gridPen, 0, y, bounds.Width, y);
            }

            // Perspective floor gives the screen a subtle sci-fi depth.
            int horizon = (int)(bounds.Height * .66f);
            PointF vanishing = new PointF(bounds.Width * .5f, horizon);
            using (var floorPen = new Pen(Color.FromArgb(25, 0, 205, 255), 1f))
            {
                for (int x = -bounds.Width; x <= bounds.Width * 2; x += 90)
                    g.DrawLine(floorPen, vanishing, new PointF(x, bounds.Height));
                for (int i = 1; i <= 7; i++)
                {
                    float t = i / 7f;
                    float y = horizon + (bounds.Height - horizon) * t * t;
                    g.DrawLine(floorPen, 0, y, bounds.Width, y);
                }
            }

            // Connected HUD points, kept deliberately low contrast behind the controls.
            PointF[] nodes =
            {
                new PointF(bounds.Width*.10f,bounds.Height*.20f), new PointF(bounds.Width*.28f,bounds.Height*.13f),
                new PointF(bounds.Width*.43f,bounds.Height*.25f), new PointF(bounds.Width*.65f,bounds.Height*.16f),
                new PointF(bounds.Width*.84f,bounds.Height*.30f), new PointF(bounds.Width*.17f,bounds.Height*.54f),
                new PointF(bounds.Width*.39f,bounds.Height*.46f), new PointF(bounds.Width*.72f,bounds.Height*.55f),
                new PointF(bounds.Width*.91f,bounds.Height*.67f)
            };
            int[,] links = { {0,1},{1,2},{2,3},{3,4},{0,5},{2,6},{6,7},{7,8},{5,6} };
            using (var linkPen = new Pen(Color.FromArgb(30, 45, 185, 245), 1f))
            using (var nodePen = new Pen(Color.FromArgb(105, 0, 220, 255), 1f))
            using (var nodeBrush = new SolidBrush(Color.FromArgb(105, 25, 190, 255)))
            {
                for (int i = 0; i < links.GetLength(0); i++)
                    g.DrawLine(linkPen, nodes[links[i,0]], nodes[links[i,1]]);
                foreach (PointF p in nodes)
                {
                    g.FillEllipse(nodeBrush, p.X-2.2f, p.Y-2.2f, 4.4f, 4.4f);
                    g.DrawEllipse(nodePen, p.X-5f, p.Y-5f, 10f, 10f);
                }
            }

            // Orbital interface detail.
            float ox = bounds.Width * .82f, oy = bounds.Height * .22f;
            using (var ringPen = new Pen(Color.FromArgb(31, 70, 190, 255), 1f))
            {
                g.DrawEllipse(ringPen, ox-72, oy-24, 144, 48);
                g.DrawEllipse(ringPen, ox-52, oy-52, 104, 104);
                g.DrawArc(ringPen, ox-88, oy-88, 176, 176, 205, 105);
            }

            // Soft scan lines and neon corner brackets.
            using (var scanPen = new Pen(Color.FromArgb(8, 120, 175, 220), 1f))
                for (int y = 0; y < bounds.Height; y += 5) g.DrawLine(scanPen, 0, y, bounds.Width, y);

            using (var glowPen = new Pen(Color.FromArgb(125, 0, 205, 255), 1.4f))
            using (var softPen = new Pen(Color.FromArgb(32, 95, 110, 255), 4f))
            {
                int m = 14, c = 38;
                Point[][] corners =
                {
                    new[] { new Point(m,m+c), new Point(m,m), new Point(m+c,m) },
                    new[] { new Point(bounds.Width-m-c,m), new Point(bounds.Width-m,m), new Point(bounds.Width-m,m+c) },
                    new[] { new Point(m,bounds.Height-m-c), new Point(m,bounds.Height-m), new Point(m+c,bounds.Height-m) },
                    new[] { new Point(bounds.Width-m-c,bounds.Height-m), new Point(bounds.Width-m,bounds.Height-m), new Point(bounds.Width-m,bounds.Height-m-c) }
                };
                foreach (Point[] corner in corners)
                {
                    g.DrawLines(softPen, corner);
                    g.DrawLines(glowPen, corner);
                }
            }
        }

        static void StyleNeonButton(Button button, Color accent)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(35, 42, 68);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(48, 42, 82);
            button.BackColor = Color.FromArgb(13, 23, 43);
            button.ForeColor = Color.FromArgb(235, 248, 255);
            button.Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold);
            button.MinimumSize = new Size(button.MinimumSize.Width, 48);
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
            button.Padding = new Padding(14, 5, 12, 5);
            button.TabStop = true;

            bool hovered = false;
            bool pressed = false;
            void UpdateRoundedRegion()
            {
                if (button.Width < 8 || button.Height < 8) return;
                using (var path = new GraphicsPath())
                {
                    int radius = Math.Min(12, Math.Min(button.Width, button.Height) / 4);
                    int d = radius * 2;
                    path.AddArc(0, 0, d, d, 180, 90);
                    path.AddArc(button.Width - d - 1, 0, d, d, 270, 90);
                    path.AddArc(button.Width - d - 1, button.Height - d - 1, d, d, 0, 90);
                    path.AddArc(0, button.Height - d - 1, d, d, 90, 90);
                    path.CloseFigure();
                    Region previous = button.Region;
                    button.Region = new Region(path);
                    if (previous != null) previous.Dispose();
                }
            }
            UpdateRoundedRegion();
            button.Resize += (sender, args) => UpdateRoundedRegion();

            button.MouseEnter += (sender, args) =>
            {
                if (!button.Enabled) return;
                hovered = true;
                button.ForeColor = Color.White;
                button.BackColor = Color.FromArgb(27, 43, 69);
                button.Invalidate();
            };
            button.MouseLeave += (sender, args) =>
            {
                hovered = false;
                pressed = false;
                if (button.Enabled)
                {
                    button.ForeColor = Color.FromArgb(235, 248, 255);
                    button.BackColor = Color.FromArgb(13, 23, 43);
                }
                button.Invalidate();
            };
            button.MouseDown += (sender, args) =>
            {
                if (!button.Enabled || args.Button != MouseButtons.Left) return;
                pressed = true;
                button.BackColor = Color.FromArgb(39, 37, 73);
                button.Invalidate();
            };
            button.MouseUp += (sender, args) =>
            {
                pressed = false;
                if (button.Enabled)
                    button.BackColor = hovered ? Color.FromArgb(27, 43, 69) : Color.FromArgb(13, 23, 43);
                button.Invalidate();
            };
            button.EnabledChanged += (sender, args) =>
            {
                button.ForeColor = button.Enabled ? Color.FromArgb(235, 248, 255) : Color.FromArgb(105, 125, 145);
                button.BackColor = button.Enabled ? Color.FromArgb(13, 23, 43) : Color.FromArgb(20, 25, 36);
                button.Invalidate();
            };
            button.Paint += (sender, args) =>
            {
                Graphics g = args.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle r = button.ClientRectangle;
                r.Width -= 2;
                r.Height -= 2;
                if (r.Width < 8 || r.Height < 8) return;

                using (var path = new GraphicsPath())
                {
                    int radius = Math.Min(11, Math.Min(r.Width, r.Height) / 4);
                    int d = radius * 2;
                    path.AddArc(r.Left, r.Top, d, d, 180, 90);
                    path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                    path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();

                    Color edge = pressed ? Color.White :
                        (hovered ? Color.FromArgb(245, accent) : Color.FromArgb(150, accent));
                    using (var pen = new Pen(edge, hovered || pressed ? 1.8f : 1.1f))
                        g.DrawPath(pen, path);
                }

                // Slim luminous marker: clear visual hierarchy without a heavy neon frame.
                using (var marker = new LinearGradientBrush(
                    new Rectangle(7, 10, 3, Math.Max(8, r.Height - 20)),
                    Color.FromArgb(80, accent), accent, 90f))
                using (var markerPath = new GraphicsPath())
                {
                    markerPath.AddRectangle(new Rectangle(7, 10, 3, Math.Max(8, r.Height - 20)));
                    g.FillPath(marker, markerPath);
                }

                if (hovered || pressed)
                {
                    using (var glow = new Pen(Color.FromArgb(55, accent), 4f))
                    {
                        glow.LineJoin = LineJoin.Round;
                        Rectangle glowRect = Rectangle.Inflate(r, -3, -3);
                        if (glowRect.Width > 8 && glowRect.Height > 8)
                            g.DrawRectangle(glow, glowRect);
                    }
                }
            };
        }

        static void BuildUI()
        {
            _form = new Form {
                Text = "ZeroCable",
                Width = 800,
                Height = 600,
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = Color.FromArgb(7, 12, 29),
                MinimumSize = new Size(480, 420), // Permet l'ancrage Windows à 50 % de l'écran (Win+← / Win+→).
                WindowState = FormWindowState.Maximized
            };

            _loadingPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(7, 12, 29) };
            _loadingPanel.Paint += DrawNebulaBackground;

            var brandTitle = new Label {
                Text = "ZERO CABLE  //  WIRELESS BRIDGE",
                Location = new Point(30, 18),
                Size = new Size(360, 28),
                ForeColor = Color.FromArgb(105, 225, 255),
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI Semibold", 11, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            _loadingPanel.Controls.Add(brandTitle);

            _status = new Label {
                Text = "Initialisation de ZeroCable…",
                Location = new Point(20, 48),
                Width = Math.Max(300, _form.ClientSize.Width - 40),
                Height = 42,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(0, 240, 255),
                Font = new Font("Segoe UI", 16, FontStyle.Bold)
            };

            _manualIpBox = new ComboBox {
                Location = new Point(30, 120),
                Size = new Size(420, 42),
                Font = new Font("Consolas", 14, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 240, 255),
                BackColor = Color.FromArgb(10, 14, 23),
                DropDownStyle = ComboBoxStyle.DropDown,
                AutoCompleteMode = AutoCompleteMode.SuggestAppend,
                AutoCompleteSource = AutoCompleteSource.CustomSource,
                Visible = true
            };
            _manualIpBox.Items.Clear();
            RefreshKnownIpSuggestions();
            _manualIpBox.Text = "192.168.43.1";
            _manualIpBox.KeyDown += (sender, args) => {
                if (args.KeyCode == Keys.Enter) {
                    args.SuppressKeyPress = true;
                    _manualConnectBtn.PerformClick();
                }
            };

            // Logo de marque intégré à l'application : il reste visible hors connexion.
            _brandLogo = new PictureBox {
                Size = new Size(390, 216),
                BackColor = Color.Transparent,
                SizeMode = PictureBoxSizeMode.Zoom,
                TabStop = false
            };
            using (Stream logoStream = typeof(Program).Assembly.GetManifestResourceStream("ZeroCable.Assets.Brand.ARLYX.png"))
            {
                if (logoStream != null)
                {
                    using (Image loadedLogo = Image.FromStream(logoStream))
                        _brandLogo.Image = new Bitmap(loadedLogo);
                }
            }
            _brandLogo.Paint += (sender, args) => DrawLogoLightSweep(args.Graphics, _brandLogo.ClientRectangle);

            _manualConnectBtn = new Button {
                Text = "🔗 Connecter",
                Location = new Point(500, 120),
                Size = new Size(210, 42),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(0, 140, 200),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Visible = true
            };
            StyleNeonButton(_manualConnectBtn, Color.FromArgb(0, 220, 255));
            _form.AcceptButton = _manualConnectBtn;

            _scanPhoneQrBtn = new Button {
                Text = "📷 Scanner le QR du téléphone (webcam)",
                Size = new Size(340, 42),
                BackColor = Color.FromArgb(0, 110, 150),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 10, FontStyle.Bold)
            };
            StyleNeonButton(_scanPhoneQrBtn, Color.FromArgb(0, 220, 255));
            _scanPhoneQrBtn.Click += (s, e) => {
                // Le scan QR prend la priorité et interrompt toute recherche en arrière-plan.
                _isSearching = false;
                Interlocked.Exchange(ref _connectionClaimed, 0);
                _scanPhoneQrBtn.Enabled = false;
                try {
                    PhoneQrHotspotScanner.ShowScanner(_form, async connection => {
                        SaveIpToMemory(connection.Ip, connection.Port);
                        SavePhoneIdentity(connection.DeviceId, connection.Signature, connection.Name, connection.Ip, connection.Port);
                        _status.Text = $"Téléphone {connection.Name} détecté : chargement de la page…";
                        _status.ForeColor = Color.Orange;
                        bool opened = await LoadPageAndWaitAsync(connection.Ip, connection.Port);
                        if (opened)
                        {
                            // Enregistrer l'adresse réellement utilisée avec succès, jamais
                            // uniquement l'adresse éventuellement périmée du QR.
                            ConnectionCache.Save(new CachedConnection
                            {
                                Ssid = connection.Ssid,
                                Pass = connection.Password,
                                Did = connection.DeviceId,
                                Port = connection.Port,
                                Ip = connection.Ip,
                                Name = connection.Name
                            });
                        }
                        return opened;
                    });
                } finally {
                    if (!_form.IsDisposed) _scanPhoneQrBtn.Enabled = true;
                }
            };

            _pcHotspotModeBtn = new Button {
                Text = "Créer le point d’accès Wi-Fi du PC",
                Size = new Size(340, 42),
                BackColor = Color.FromArgb(45, 75, 105),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 10, FontStyle.Bold)
            };
            StyleNeonButton(_pcHotspotModeBtn, Color.FromArgb(85, 135, 255));
            _pcHotspotModeBtn.Click += (s, e) => {
                _pcHotspotMode = true;
                _qrPanel.Visible = true;
                _qrInfo.Text = "Activez le Point d'accès mobile Windows, connectez le téléphone à son Wi-Fi, puis actualisez le QR.";
                try {
                    Process.Start(new ProcessStartInfo {
                        FileName = "ms-settings:network-mobilehotspot",
                        UseShellExecute = true
                    });
                } catch (Exception ex) {
                    _status.Text = "Ouvrez Paramètres > Réseau et Internet > Point d'accès mobile : " + ex.Message;
                }
                SetupPcQr();
                LayoutPairingControls();
                _qrPanel.BringToFront();
            };

            _refreshPcQrBtn = new Button {
                Text = "↻ Actualiser le QR du PC",
                Size = new Size(340, 38),
                BackColor = Color.FromArgb(28, 52, 75),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Visible = false
            };
            StyleNeonButton(_refreshPcQrBtn, Color.FromArgb(0, 220, 255));
            _refreshPcQrBtn.Click += (s, e) => {
                _pcHotspotMode = true;
                SetupPcQr();
                _qrPanel.Visible = true;
                _qrInfo.Text = "Connectez le téléphone au Wi-Fi du PC, puis scannez ce QR depuis ZeroCable Android.";
                _status.Text = "Mode inversé actif : le PC fournit le Wi-Fi.";
                _status.ForeColor = Color.FromArgb(0, 240, 255);
                _qrPanel.BringToFront();
            };

            _retryBtn = new Button {
                Text = "🔎 Connexion automatique — rechercher le téléphone",
                Location = new Point(500, 320),
                Width = 340,
                Height = 40,
                BackColor = Color.FromArgb(35, 55, 78),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                Visible = true
            };
            StyleNeonButton(_retryBtn, Color.FromArgb(145, 105, 255));
            _retryBtn.Click += (s, e) => {
                _retryBtn.Enabled = false;
                _status.Text = "Recherche automatique du téléphone sur le réseau…";
                _status.ForeColor = Color.Orange;
                Interlocked.Exchange(ref _connectionClaimed, 0);
                StartAutoDiscovery();
                var retryTimer = new System.Windows.Forms.Timer { Interval = 2500 };
                retryTimer.Tick += (sender, args) => {
                    retryTimer.Stop();
                    retryTimer.Dispose();
                    if (!_form.IsDisposed) _retryBtn.Enabled = true;
                };
                retryTimer.Start();
            };

            _manualConnectBtn.Click += (s, e) => {
                string rawAddress = _manualIpBox.Text.Trim();
                if (!TryParseServerAddress(rawAddress, out string host, out int port)) {
                    MessageBox.Show("Adresse invalide. Exemple : 192.168.43.1 ou 192.168.43.1:8080", "ZeroCable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // Connexion manuelle directe : le contrôle de disponibilité est fait
                // par le chargement réel de la page, sans exiger un endpoint /ping.
                _isSearching = false;
                _manualConnectBtn.Enabled = false;
                _status.Text = $"Connexion manuelle à {host}:{port}...";
                _status.ForeColor = Color.Orange;
                SaveIpToMemory(host, port);
                RefreshKnownIpSuggestions();
                LoadPage(host, port);
                _manualConnectBtn.Enabled = true;
            };

            _loadingPanel.Controls.Add(_status);
            _loadingPanel.Controls.Add(_manualIpBox);
            _loadingPanel.Controls.Add(_manualConnectBtn);
            _loadingPanel.Controls.Add(_brandLogo);
            _loadingPanel.Controls.Add(_scanPhoneQrBtn);
            _loadingPanel.Controls.Add(_pcHotspotModeBtn);
            _loadingPanel.Controls.Add(_refreshPcQrBtn);
            _loadingPanel.Controls.Add(_retryBtn);
            _form.Controls.Add(_loadingPanel);
            _loadingPanel.BringToFront();

            // QR juste sous la saisie IP : l'utilisateur choisit la saisie ou le scan.
            _qrPanel = new Panel {
                Size = new Size(260, 270),
                Location = new Point(30, 180),
                BackColor = Color.FromArgb(12, 24, 48),
                BorderStyle = BorderStyle.FixedSingle,
                Anchor = AnchorStyles.Top,
                Visible = false
            };
            _qrPicture = new PictureBox {
                Location = new Point(25, 10), Size = new Size(210, 210),
                BackColor = Color.White, SizeMode = PictureBoxSizeMode.Zoom,
                Visible = true
            };
            _qrInfo = new Label {
                Location = new Point(8, 224), Size = new Size(244, 38),
                ForeColor = Color.FromArgb(110, 235, 255),
                BackColor = Color.FromArgb(12, 24, 48),
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "SCANNEZ POUR CONNECTER LE TÉLÉPHONE",
                Visible = true
            };
            _qrPanel.Controls.Add(_qrPicture);
            _qrPanel.Controls.Add(_qrInfo);
            _loadingPanel.Controls.Add(_qrPanel);

            // Recalcule les positions après maximisation/redimensionnement :
            // le champ IP, le bouton et le QR restent centrés et visibles.
            void LayoutPairingControls()
            {
                int margin = 30;
                int available = Math.Max(620, _loadingPanel.ClientSize.Width - margin * 2);
                int gap = 12;
                int left = margin;
                int top = 122;

                // Réserve à gauche le champ IP ET son bouton Connexion côte à côte.
                // Les autres commandes restent regroupées dans la colonne de droite.
                int actionColumnWidth = Math.Max(260, Math.Min(340, available * 38 / 100));
                int leftGroupWidth = Math.Max(320, available - actionColumnWidth - 28);
                int connectWidth = Math.Max(126, Math.Min(158, leftGroupWidth * 32 / 100));
                int ipWidth = Math.Max(190, leftGroupWidth - connectWidth - gap);
                int right = left + leftGroupWidth + 28;

                // Statut WebView2 / connexion toujours visible en haut.
                _status.Left = margin;
                _status.Top = 48;
                _status.Width = Math.Max(300, _loadingPanel.ClientSize.Width - margin * 2);

                _manualIpBox.Left = left;
                _manualIpBox.Top = top;
                _manualIpBox.Width = ipWidth;
                _manualIpBox.Height = 42;

                // Le bouton Connexion reste immédiatement à droite du champ IP.
                _manualConnectBtn.Left = _manualIpBox.Right + gap;
                _manualConnectBtn.Top = top;
                _manualConnectBtn.Width = connectWidth;
                _manualConnectBtn.Height = 42;

                _scanPhoneQrBtn.Left = right;
                _scanPhoneQrBtn.Top = top;
                _scanPhoneQrBtn.Width = actionColumnWidth;
                _pcHotspotModeBtn.Left = right;
                _pcHotspotModeBtn.Top = top + 54;
                _pcHotspotModeBtn.Width = actionColumnWidth;
                _refreshPcQrBtn.Left = right;
                _refreshPcQrBtn.Top = top + 108;
                _refreshPcQrBtn.Width = actionColumnWidth;
                _refreshPcQrBtn.Visible = _pcHotspotMode;

                _retryBtn.Left = right;
                _retryBtn.Top = top + (_pcHotspotMode ? 154 : 108);
                _retryBtn.Width = actionColumnWidth;

                // Logo ARLYX : centré au milieu exact de la fenêtre, horizontalement et verticalement.
                int logoWidth = Math.Min(390, Math.Max(250, _loadingPanel.ClientSize.Width * 30 / 100));
                _brandLogo.Size = new Size(logoWidth, (int)(logoWidth / 1.81));
                _brandLogo.Left = (_loadingPanel.ClientSize.Width - _brandLogo.Width) / 2;
                _brandLogo.Top = (_loadingPanel.ClientSize.Height - _brandLogo.Height) / 2;
                _brandLogo.Visible = true;

                // Le QR reste dans le coin inférieur droit pour ne pas recouvrir le logo centré.
                _qrPanel.Left = Math.Max(12, _loadingPanel.ClientSize.Width - _qrPanel.Width - 24);
                _qrPanel.Top = Math.Max(12, _loadingPanel.ClientSize.Height - _qrPanel.Height - 24);
                _qrPanel.Visible = _pcHotspotMode;
            }
            _loadingPanel.Resize += (s, e) => LayoutPairingControls();
            LayoutPairingControls();
            // Le panneau de connexion doit rester au-dessus du navigateur,
            // y compris après les changements de visibilité et de redimensionnement.
            _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
            _form.Controls.Add(_web);

            void KeepPairingUiOnTop()
            {
                if (_loadingPanel == null || _loadingPanel.IsDisposed || _phonePageConnected) return;
                _loadingPanel.Visible = true;
                _loadingPanel.BringToFront();
                _qrPanel.Visible = _pcHotspotMode;
                _qrPicture.Visible = true;
                _qrInfo.Visible = true;
                _qrPanel.BringToFront();
                _manualIpBox.Visible = true;
                _manualConnectBtn.Visible = true;
                _scanPhoneQrBtn.Visible = true;
                _pcHotspotModeBtn.Visible = true;
                _manualIpBox.BringToFront();
                _manualConnectBtn.BringToFront();
            }

            _loadingPanel.Resize += (s, e) =>
            {
                LayoutPairingControls();
                KeepPairingUiOnTop();
            };

            _form.Shown += (s, e) =>
            {
                // Le QR PC est préparé pour le mode inversé, mais reste masqué
                // tant que l'utilisateur n'a pas choisi ce mode.
                SetupPcQr();
                _qrPanel.Visible = _pcHotspotMode;
                LayoutPairingControls();
                KeepPairingUiOnTop();
                _qrPicture.Refresh();
                _qrPanel.Refresh();

                // Balayage lumineux cyan continu sur le logo.
                _logoSweepTimer = new System.Windows.Forms.Timer { Interval = 30 };
                _logoSweepTimer.Tick += (sender, args) =>
                {
                    if (_brandLogo == null || _brandLogo.IsDisposed || !_brandLogo.Visible) return;
                    _logoSweepX += Math.Max(5f, _brandLogo.Width / 48f);
                    if (_logoSweepX > _brandLogo.Width + 120f) _logoSweepX = -120f;
                    _brandLogo.Invalidate();
                };
                _logoSweepTimer.Start();

                // À l'ouverture, le curseur est déjà dans le champ IP.
                // Ctrl+A permet de remplacer immédiatement l'adresse proposée.
                _form.BeginInvoke(new Action(() =>
                {
                    if (_manualIpBox == null || _manualIpBox.IsDisposed || !_manualIpBox.Visible) return;
                    _manualIpBox.Focus();
                    _manualIpBox.SelectAll();
                }));
            };

            _form.Resize += (s, e) =>
            {
                if (_form.WindowState != FormWindowState.Minimized)
                    KeepPairingUiOnTop();
            };

            KeepPairingUiOnTop();

            // Bouton flottant de téléchargement supprimé : aucune icône superposée à la page.\n\n            // ==========================================
            // PANNEAU DES TÉLÉCHARGEMENTS
            // ==========================================
            _downloadPanel = new Panel {
                Size = new Size(500, 400),
                BackColor = Color.FromArgb(30, 30, 30),
                Visible = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            _downloadPanel.Location = new Point(_form.Width - 520, _form.Height - 440);
            _downloadPanel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

            Label titleDownload = new Label {
                Text = "Téléchargements",
                Dock = DockStyle.Top,
                Height = 40,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 14, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(10, 0, 0, 0)
            };

            Button closeDownloadBtn = new Button {
                Text = "X",
                Size = new Size(40, 40),
                Dock = DockStyle.Right,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 12, FontStyle.Bold)
            };
            closeDownloadBtn.FlatAppearance.BorderSize = 0;
            closeDownloadBtn.Click += (s, e) => { _downloadPanel.Visible = false; _isDownloadPanelOpen = false; };

            _btnOpenFolder = new Button {
                Text = "Ouvrir le dossier des téléchargements",
                Dock = DockStyle.Bottom,
                Height = 40,
                BackColor = Color.FromArgb(0, 120, 215),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat
            };
            _btnOpenFolder.FlatAppearance.BorderSize = 0;
            _btnOpenFolder.Click += (s, e) => {
                Process.Start("explorer.exe", _downloadFolder);
            };

            _downloadList = new ListBox {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(45, 45, 45),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 11),
                ItemHeight = 25,
                DrawMode = DrawMode.OwnerDrawFixed
            };

            _downloadList.DrawItem += (s, e) => {
                e.DrawBackground();
                string text = _downloadList.Items[e.Index].ToString();
                Brush brush = Brushes.White;
                if (text.Contains("[Terminé]")) brush = Brushes.LimeGreen;
                else if (text.Contains("[En cours]")) brush = Brushes.Orange;
                else if (text.Contains("[Erreur]")) brush = Brushes.Red;
                else if (text.Contains("[Compression...]")) brush = Brushes.Orange;
                else if (text.Contains("[Debug]")) brush = Brushes.Cyan;
                else if (text.Contains("[Info]")) brush = Brushes.LightBlue;

                e.Graphics.DrawString(text, e.Font, brush, e.Bounds);
                e.DrawFocusRectangle();
            };

            _downloadPanel.Controls.Add(_downloadList);
            _downloadPanel.Controls.Add(closeDownloadBtn);
            _downloadPanel.Controls.Add(titleDownload);
            _downloadPanel.Controls.Add(_btnOpenFolder);

            _form.Controls.Add(_downloadPanel);
            _downloadPanel.BringToFront();

            // ==========================================
            // DRAG & DROP : compresser un dossier déposé
            // dans SON PROPRE dossier parent
            // ==========================================
            _form.AllowDrop = true;

            _form.DragEnter += (s, e) => {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
                else
                    e.Effect = DragDropEffects.None;
            };

            _form.DragDrop += (s, e) => {
                string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (paths == null || paths.Length == 0) return;

                foreach (string path in paths)
                {
                    if (Directory.Exists(path))
                    {
                        CompressFolderInPlace(path);
                    }
                    else if (File.Exists(path))
                    {
                        // Un fichier déposé : on le copie à côté de lui-même ? Non — on le compresse en .zip
                        CompressFileInPlace(path);
                    }
                }
            };

            // ==========================================
            // INITIALISATION WEBVIEW
            // ==========================================
            _form.Load += async (s, e) => {
                try {
                    // Le profil WebView2 ne doit jamais être créé dans le dossier d'installation.
                    // Certains PC refusent malgré tout LocalAppData (profil Windows redirigé,
                    // droits/antivirus). On essaie alors un dossier temporaire propre à l'utilisateur.
                    // Profil isolé par lancement : aucun cache/cookie de connexion ne persiste entre deux sessions.
                    string[] webViewDataCandidates = { _webViewSessionFolder };

                    CoreWebView2Environment env = null;
                    Exception lastWebViewSetupError = null;
                    foreach (string candidate in webViewDataCandidates)
                    {
                        try
                        {
                            Directory.CreateDirectory(candidate);

                            // Vérifier les droits d'écriture avant de demander à Chromium
                            // de créer son profil, afin de pouvoir basculer proprement si besoin.
                            string writeTest = Path.Combine(candidate, ".zerocable-write-test");
                            File.WriteAllText(writeTest, "ok");
                            File.Delete(writeTest);

                            env = await CoreWebView2Environment.CreateAsync(
                                browserExecutableFolder: null,
                                userDataFolder: candidate,
                                options: null);
                            Debug.WriteLine("[WebView2] Profil utilisateur : " + candidate);
                            break;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            lastWebViewSetupError = ex;
                            Debug.WriteLine("[WebView2] Accès refusé au profil " + candidate + " : " + ex.Message);
                        }
                        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80070005))
                        {
                            lastWebViewSetupError = ex;
                            Debug.WriteLine("[WebView2] E_ACCESSDENIED pour " + candidate + " : " + ex.Message);
                        }
                    }

                    if (env == null)
                    {
                        string details = lastWebViewSetupError?.Message ?? "Aucun dossier de profil accessible.";
                        throw new InvalidOperationException(
                            "Impossible de créer le profil WebView2 dans LocalAppData ou Temp. " + details,
                            lastWebViewSetupError);
                    }

                    await _web.EnsureCoreWebView2Async(env);

                    _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    _web.CoreWebView2.Settings.IsStatusBarEnabled = false;

                    _web.CoreWebView2.NavigationCompleted += (a, b) => {
                        if (b.IsSuccess) {
                            // On masque les options de jumelage uniquement après
                            // confirmation réelle : la page du téléphone est chargée.
                            _phonePageConnected = true;
                            _pendingNavigationUrl = "";
                            // Fermer aussi le scanner si la connexion automatique a gagné
                            // la course pendant qu'il était encore ouvert.
                            PhoneQrHotspotScanner.NotifyPhoneDetected(
                                _web.Source?.Host ?? "", _connectedPort);
                            _loadingPanel.Visible = false;
                            _web.Visible = true;
                        } else {
                            // L'adresse détectée n'est pas encore validée :
                            // garder QR + saisie manuelle disponibles.
                            _phonePageConnected = false;
                            _pendingNavigationUrl = "";
                            Interlocked.Exchange(ref _connectionClaimed, 0);
                            _loadingPanel.Visible = true;
                            _web.Visible = false;
                            _status.Text = $"Connexion interrompue : {b.WebErrorStatus}. Nouvelle tentative automatique en arrière-plan ; vous pouvez aussi scanner le QR ou saisir l'adresse IP.";
                            _status.ForeColor = Color.Red;
                            _qrPanel.Visible = true;
                            _manualIpBox.Visible = true;
                            _manualConnectBtn.Visible = true;
                            _retryBtn.Visible = true;
                            _loadingPanel.BringToFront();
                            _qrPanel.BringToFront();
                        }
                    };

                    // Reconnexion persistante : après WebView2 et ses écouteurs, mais avant
                    // la découverte générale. Si le cache ne permet pas de retrouver le téléphone,
                    // le flux de découverte existant reste inchangé.
                    bool restoredFromCache = await TryAutoReconnectCachedAsync();
                    if (!restoredFromCache)
                        StartAutoDiscovery();

                    // Laisser WebView2 gérer nativement les téléchargements, les fenêtres
                    // et le glisser-déposer sortant, comme un navigateur Chromium normal.
                    // Ne pas intercepter NewWindowRequested/DownloadStarting : ces
                    // interceptions forçaient les fichiers dans Downloads\ZeroCable et
                    // empêchaient le transfert direct vers le dossier Windows survolé.

                } catch (Exception ex) {
                    _status.Text = "Erreur WebView2 : " + ex.Message;
                    _status.ForeColor = Color.Red;
                }
            };
        }

        // ==========================================
        // COMPRESSION D'UN DOSSIER DÉPOSÉ → ZIP DANS SON DOSSIER PARENT
        // ==========================================
        static async void CompressFolderInPlace(string folderPath)
        {
            string cleanPath = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parentDir = Path.GetDirectoryName(cleanPath);
            string folderName = Path.GetFileName(cleanPath);

            if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(folderName))
            {
                AddDownloadMessage($"[Erreur] Dossier invalide : {folderPath}");
                return;
            }

            string zipPath = Path.Combine(parentDir, folderName + ".zip");

            // Ne pas écraser un ZIP existant
            if (File.Exists(zipPath))
                zipPath = Path.Combine(parentDir, folderName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip");

            int index = -1;
            _form.BeginInvoke(new Action(() => {
                index = _downloadList.Items.Add($"[Compression...] {folderName}");
                _downloadList.TopIndex = _downloadList.Items.Count - 1;
                if (!_isDownloadPanelOpen) ToggleDownloadPanel();
            }));

            try
            {
                await Task.Run(() => {
                    if (File.Exists(zipPath)) File.Delete(zipPath);
                    ZipFile.CreateFromDirectory(cleanPath, zipPath, CompressionLevel.Optimal, false);
                });

                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count)
                    {
                        _downloadList.Items[index] = $"[Terminé] {Path.GetFileName(zipPath)} → {parentDir}";
                        _downloadList.Invalidate();
                    }
                }));
            }
            catch (Exception ex)
            {
                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count)
                    {
                        _downloadList.Items[index] = $"[Erreur] {folderName} : {ex.Message}";
                        _downloadList.Invalidate();
                    }
                }));
            }
        }

        // ==========================================
        // COMPRESSION D'UN FICHIER DÉPOSÉ → ZIP DANS SON DOSSIER PARENT
        // ==========================================
        static async void CompressFileInPlace(string filePath)
        {
            string parentDir = Path.GetDirectoryName(filePath);
            string fileName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
            {
                AddDownloadMessage($"[Erreur] Fichier invalide : {filePath}");
                return;
            }

            // Si c'est déjà un ZIP, on ne fait rien
            if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                AddDownloadMessage($"[Info] {fileName} est déjà un ZIP");
                return;
            }

            string zipPath = Path.Combine(parentDir, fileName + ".zip");
            if (File.Exists(zipPath))
                zipPath = Path.Combine(parentDir, fileName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip");

            int index = -1;
            _form.BeginInvoke(new Action(() => {
                index = _downloadList.Items.Add($"[Compression...] {fileName}");
                _downloadList.TopIndex = _downloadList.Items.Count - 1;
                if (!_isDownloadPanelOpen) ToggleDownloadPanel();
            }));

            try
            {
                await Task.Run(() => {
                    if (File.Exists(zipPath)) File.Delete(zipPath);
                    using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                    {
                        zip.CreateEntryFromFile(filePath, fileName, CompressionLevel.Optimal);
                    }
                });

                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count)
                    {
                        _downloadList.Items[index] = $"[Terminé] {Path.GetFileName(zipPath)} → {parentDir}";
                        _downloadList.Invalidate();
                    }
                }));
            }
            catch (Exception ex)
            {
                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count)
                    {
                        _downloadList.Items[index] = $"[Erreur] {fileName} : {ex.Message}";
                        _downloadList.Invalidate();
                    }
                }));
            }
        }

        static string GetSafeDownloadFileName(string contentDisposition, string downloadUri)
        {
            string name = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(contentDisposition))
                {
                    var parsed = System.Net.Http.Headers.ContentDispositionHeaderValue.Parse(contentDisposition);
                    name = parsed.FileNameStar ?? parsed.FileName;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        name = name.Trim().Trim('"');
                        name = Uri.UnescapeDataString(name);
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(name))
            {
                try { name = Path.GetFileName(new Uri(downloadUri).AbsolutePath); } catch { }
                if (!string.IsNullOrWhiteSpace(name))
                    try { name = Uri.UnescapeDataString(name); } catch { }
            }

            if (string.IsNullOrWhiteSpace(name) || name == "/" || name == ".")
                name = "Fichier_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bin";

            name = Path.GetFileName(name);
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        static string GetUniqueDownloadPath(string fileName)
        {
            string path = Path.Combine(_downloadFolder, fileName);
            if (!File.Exists(path)) return path;

            string name = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            int index = 1;
            do
            {
                path = Path.Combine(_downloadFolder, name + " (" + index++ + ")" + ext);
            } while (File.Exists(path));
            return path;
        }

        static void UpdateTransferStatus(string message, Color color)
        {
            if (_form == null || _form.IsDisposed) return;
            try
            {
                _form.BeginInvoke(new Action(() =>
                {
                    if (_status != null)
                    {
                        _status.Text = message;
                        _status.ForeColor = color;
                    }
                }));
            }
            catch (InvalidOperationException) { }
        }

        // ==========================================
        // TÉLÉCHARGEMENT FIABLE DEPUIS LE TÉLÉPHONE
        // Les fichiers sont enregistrés dans Downloads\\ZeroCable.
        // Pas de DoDragDrop déclenché après coup : cette technique
        // annulait souvent le transfert car aucun bouton de souris
        // n'était maintenu au moment où Windows lançait le glisser-déposer.
        // ==========================================
        static async void TriggerHttpDownload(string url)
        {
            string fileName = null;
            bool looksLikeFolder =
                url.IndexOf("download_zip", StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("folder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("dossier", StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("directory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("zip", StringComparison.OrdinalIgnoreCase) >= 0;

            try
            {
                var uri = new Uri(url);
                string lastSegment = Path.GetFileName(uri.AbsolutePath);
                if (!string.IsNullOrWhiteSpace(lastSegment))
                    fileName = Uri.UnescapeDataString(lastSegment);
            }
            catch { }

            if (string.IsNullOrWhiteSpace(fileName) || !fileName.Contains("."))
                fileName = (looksLikeFolder ? "Dossier_" : "Fichier_")
                    + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                    + (looksLikeFolder ? ".zip" : ".bin");

            if (looksLikeFolder && !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                fileName += ".zip";

            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');

            int index = -1;
            string partialPath = null;
            try
            {
                if (_form == null || _form.IsDisposed) return;
                Directory.CreateDirectory(_downloadFolder);

                _form.BeginInvoke(new Action(() =>
                {
                    if (_downloadList != null)
                    {
                        index = _downloadList.Items.Add("[Connexion] " + fileName);
                        _downloadList.TopIndex = _downloadList.Items.Count - 1;
                    }
                    _status.Text = "Réception de " + fileName + "…";
                    _status.ForeColor = Color.DeepSkyBlue;
                }));

                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(30);
                    using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                    {
                        response.EnsureSuccessStatusCode();

                        var disposition = response.Content.Headers.ContentDisposition;
                        string serverName = disposition?.FileNameStar;
                        if (string.IsNullOrWhiteSpace(serverName))
                            serverName = disposition?.FileName;

                        if (!string.IsNullOrWhiteSpace(serverName))
                        {
                            serverName = serverName.Trim().Trim('"');
                            try { serverName = Uri.UnescapeDataString(serverName); } catch { }
                            foreach (char c in Path.GetInvalidFileNameChars())
                                serverName = serverName.Replace(c, '_');
                            if (looksLikeFolder && !serverName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                                serverName += ".zip";
                            if (!string.IsNullOrWhiteSpace(serverName))
                                fileName = serverName;
                        }

                        string destinationPath = Path.Combine(_downloadFolder, fileName);
                        if (File.Exists(destinationPath))
                        {
                            string name = Path.GetFileNameWithoutExtension(fileName);
                            string ext = Path.GetExtension(fileName);
                            destinationPath = Path.Combine(_downloadFolder,
                                name + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ext);
                        }

                        partialPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";
                        long totalBytes = response.Content.Headers.ContentLength ?? -1L;
                        long totalRead = 0;
                        long lastUiUpdate = 0;

                        using (var fileStream = new FileStream(partialPath, FileMode.CreateNew,
                            FileAccess.Write, FileShare.None, 128 * 1024, true))
                        using (var stream = await response.Content.ReadAsStreamAsync())
                        {
                            byte[] buffer = new byte[128 * 1024];
                            int read;
                            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                            {
                                await fileStream.WriteAsync(buffer, 0, read);
                                totalRead += read;

                                long now = Environment.TickCount64;
                                if (now - lastUiUpdate >= 250 || (totalBytes > 0 && totalRead >= totalBytes))
                                {
                                    lastUiUpdate = now;
                                    int progress = totalBytes > 0
                                        ? (int)Math.Min(100, totalRead * 100L / totalBytes)
                                        : -1;
                                    string progressText = progress >= 0
                                        ? "[" + progress + "%] " + fileName
                                        : "Réception : " + fileName + " (" + (totalRead / 1024) + " Ko)";
                                    if (_form != null && !_form.IsDisposed)
                                    {
                                        _form.BeginInvoke(new Action(() =>
                                        {
                                            _status.Text = progressText;
                                            if (index >= 0 && _downloadList != null && index < _downloadList.Items.Count)
                                                _downloadList.Items[index] = progressText;
                                        }));
                                    }
                                }
                            }
                            await fileStream.FlushAsync();
                        }

                        if (!File.Exists(partialPath) || new FileInfo(partialPath).Length == 0)
                            throw new IOException("Le serveur n'a envoyé aucun contenu.");

                        File.Move(partialPath, destinationPath);
                        partialPath = null;

                        string completedText = "Transfert terminé : " + Path.GetFileName(destinationPath)
                            + " — " + destinationPath;
                        if (_form != null && !_form.IsDisposed)
                        {
                            _form.BeginInvoke(new Action(() =>
                            {
                                _status.Text = completedText;
                                _status.ForeColor = Color.LimeGreen;
                                if (index >= 0 && _downloadList != null && index < _downloadList.Items.Count)
                                    _downloadList.Items[index] = "[Terminé] " + Path.GetFileName(destinationPath);
                            }));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_form != null && !_form.IsDisposed)
                {
                    _form.BeginInvoke(new Action(() =>
                    {
                        _status.Text = "Échec du transfert : " + ex.Message;
                        _status.ForeColor = Color.OrangeRed;
                        if (index >= 0 && _downloadList != null && index < _downloadList.Items.Count)
                            _downloadList.Items[index] = "[Erreur] " + fileName + " : " + ex.Message;
                    }));
                }
            }
            finally
            {
                try { if (!string.IsNullOrEmpty(partialPath) && File.Exists(partialPath)) File.Delete(partialPath); }
                catch (Exception cleanupError) { Debug.WriteLine("Nettoyage transfert : " + cleanupError.Message); }
            }
        }

        // ==========================================
        // HELPERS UI
        // ==========================================
        static void AddDownloadMessage(string msg)
        {
            _form.BeginInvoke(new Action(() => {
                _downloadList.Items.Add(msg);
                _downloadList.TopIndex = _downloadList.Items.Count - 1;
                _downloadList.Invalidate();
            }));
        }

        static void ToggleDownloadPanel()
        {
            // Ancien panneau associé à l'icône flottante désactivé.
            // Les informations de transfert restent dans la barre d'état.
            _isDownloadPanelOpen = false;
            if (_downloadPanel != null) _downloadPanel.Visible = false;
        }

        // ==========================================
        // LOGIQUE RÉSEAU (inchangée)
        // ==========================================
        static string GetCurrentWifiName()
        {
            try
            {
                Process process = new Process();
                process.StartInfo.FileName = "netsh";
                process.StartInfo.Arguments = "wlan show interfaces";
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.CreateNoWindow = true;
                process.Start();

                string output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(2000)) {
                    try { process.Kill(); } catch { }
                    return "Timeout";
                }

                foreach (string line in output.Split('\n'))
                {
                    if (line.Trim().StartsWith("SSID") && !line.Trim().StartsWith("BSSID"))
                    {
                        int index = line.IndexOf(':');
                        if (index >= 0) return line.Substring(index + 1).Trim();
                    }
                }
            }
            catch { }
            return "Inconnu (Ethernet ou non connecté)";
        }

        static List<string> LoadKnownIps()
        {
            try {
                if (!File.Exists(_configFile)) return new List<string>();
                return File.ReadAllLines(_configFile)
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            } catch { return new List<string>(); }
        }

        // Suggestions façon navigateur : historique local, filtré pendant la saisie.
        static void RefreshKnownIpSuggestions()
        {
            if (_manualIpBox == null || _manualIpBox.IsDisposed) return;
            string current = _manualIpBox.Text;
            var source = new AutoCompleteStringCollection();
            source.AddRange(LoadKnownIps().ToArray());
            _manualIpBox.AutoCompleteCustomSource = source;
            _manualIpBox.BeginUpdate();
            _manualIpBox.Items.Clear();
            foreach (string address in LoadKnownIps())
                _manualIpBox.Items.Add(address);
            _manualIpBox.EndUpdate();
            _manualIpBox.Text = current;
            _manualIpBox.SelectionStart = _manualIpBox.Text.Length;
        }

        static void SaveIpToMemory(string host, int port)
        {
            try {
                if (!IPAddress.TryParse(host, out IPAddress parsed) || !IsPrivateIPv4(parsed) ||
                    port < 1 || port > 65535) return;
                List<string> entries = LoadKnownIps();
                string entry = host + ":" + port;
                entries.RemoveAll(x => string.Equals(x.Trim(), entry, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Trim(), host, StringComparison.OrdinalIgnoreCase));
                entries.Add(entry);
                while (entries.Count > 30) entries.RemoveAt(0);
                Directory.CreateDirectory(Path.GetDirectoryName(_configFile));
                File.WriteAllLines(_configFile, entries);
                if (_manualIpBox != null && !_manualIpBox.IsDisposed) {
                    if (_manualIpBox.InvokeRequired)
                        _manualIpBox.BeginInvoke(new Action(RefreshKnownIpSuggestions));
                    else
                        RefreshKnownIpSuggestions();
                }
            } catch { }
        }

        static bool TryParseServerAddress(string input, out string host, out int port)
        {
            host = null;
            port = 8080;
            if (string.IsNullOrWhiteSpace(input)) return false;
            string value = input.Trim();
            if (!value.Contains("://")) value = "http://" + value;

            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp) return false;
            if (string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0) return false;
            if (uri.AbsolutePath != "/" && uri.AbsolutePath != "") return false;
            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;

            host = uri.Host;
            port = uri.IsDefaultPort ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 8080) : uri.Port;
            return port > 0 && port <= 65535;
        }

        // Après la recherche initiale, surveille régulièrement les adresses des téléphones déjà jumelés.
        // Cela permet de reconnecter automatiquement un téléphone enregistré lorsqu'il revient sur le même réseau.
        static void StartKnownPhoneReconnectMonitor()
        {
            if (_knownPhoneReconnectTimer != null) return;

            _knownPhoneReconnectTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _knownPhoneReconnectTimer.Tick += async (sender, args) =>
            {
                if (_form == null || _form.IsDisposed || _phonePageConnected ||
                    Volatile.Read(ref _connectionClaimed) != 0 ||
                    Interlocked.CompareExchange(ref _reconnectCheckRunning, 1, 0) != 0)
                    return;

                try
                {
                    foreach (string entry in LoadKnownIps().AsEnumerable().Reverse())
                    {
                        if (_form.IsDisposed || _phonePageConnected ||
                            Volatile.Read(ref _connectionClaimed) != 0)
                            break;

                        if (!TryParseServerAddress(entry, out string host, out int port))
                            continue;

                        bool available = await Task.Run(() => CheckIp(host, port));
                        if (!available) continue;

                        if (Interlocked.CompareExchange(ref _connectionClaimed, 1, 0) != 0)
                            break;

                        _status.Text = $"Téléphone enregistré retrouvé : {host}:{port}. Reconnexion…";
                        _status.ForeColor = Color.LimeGreen;
                        LoadPage(host, port);
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Reconnexion automatique : " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _reconnectCheckRunning, 0);
                }
            };
            _knownPhoneReconnectTimer.Start();
        }

        // Reconnexion au dernier téléphone jumelé. Le moteur de découverte UDP existant
        // reste inchangé ; cette couche ne fait que restaurer le Wi-Fi et réutiliser le cache.
        static async Task<bool> TryAutoReconnectCachedAsync()
        {
            CachedConnection cached = ConnectionCache.Load();
            if (cached == null || string.IsNullOrWhiteSpace(cached.Ssid) ||
                string.IsNullOrWhiteSpace(cached.Did) || cached.Port < 1 || cached.Port > 65535)
                return false;

            try
            {
                _status.Text = "Reconnexion au téléphone enregistré…";
                _status.ForeColor = Color.Orange;
                _loadingPanel.Visible = true;
                _web.Visible = false;

                await EnsureCachedWifiAsync(cached);
                
                string host = null;
                // L'IP réellement validée au dernier lancement est le chemin le plus rapide.
                if (!string.IsNullOrWhiteSpace(cached.Ip) &&
                    await Task.Run(() => CheckIp(cached.Ip, cached.Port)))
                    host = cached.Ip;

                // Si l'ancienne IP ne répond plus, retrouver le même téléphone par son DID.
                if (host == null)
                {
                    string announced = await FindPhoneByDeviceIdAsync(cached.Did, 8);
                    if (Uri.TryCreate(announced, UriKind.Absolute, out Uri announcedUri) &&
                        announcedUri.Scheme == Uri.UriSchemeHttp &&
                        IPAddress.TryParse(announcedUri.Host, out IPAddress announcedIp) &&
                        IsPrivateIPv4(announcedIp))
                    {
                        host = announcedIp.ToString();
                        cached.Port = announcedUri.Port;
                    }
                }

                // Dernier repli : balayage du réseau Wi-Fi actif, toujours sur la racine HTTP.
                if (host == null)
                {
                    string found = await FindPhoneOnCurrentWifiAsync(cached.Port, 12);
                    if (Uri.TryCreate(found, UriKind.Absolute, out Uri foundUri) &&
                        foundUri.Scheme == Uri.UriSchemeHttp &&
                        IPAddress.TryParse(foundUri.Host, out IPAddress foundIp) &&
                        IsPrivateIPv4(foundIp))
                    {
                        host = foundIp.ToString();
                        cached.Port = foundUri.Port;
                    }
                }

                if (host == null || !await Task.Run(() => CheckIp(host, cached.Port)))
                    throw new TimeoutException("Le téléphone enregistré n'a pas été retrouvé.");

                bool opened = await LoadPageAndWaitAsync(host, cached.Port);
                if (!opened)
                    throw new TimeoutException("La page ZeroCable n'a pas pu être chargée.");

                cached.Ip = host;
                ConnectionCache.Save(cached);
                SaveIpToMemory(host, cached.Port);
                SavePhoneIdentity(cached.Did, cached.Did, cached.Name, host, cached.Port);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[CACHE-RECONNECT] " + ex);
                _phonePageConnected = false;
                Interlocked.Exchange(ref _connectionClaimed, 0);
                _loadingPanel.Visible = true;
                _web.Visible = false;
                _status.Text = "Reconnexion automatique impossible : " + ex.GetBaseException().Message +
                    " — scannez le QR pour rétablir la connexion.";
                _status.ForeColor = Color.OrangeRed;
                return false;
            }
        }

        static async Task EnsureCachedWifiAsync(CachedConnection cached)
        {
            string current = await Task.Run(() => GetCurrentWifiName());
            if (string.Equals(current, cached.Ssid, StringComparison.OrdinalIgnoreCase))
                return; // Ne jamais interrompre un Wi-Fi déjà correct.

            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(cached.Ssid)))
                    .Replace("-", "").Substring(0, 12);
            string profileName = "ZeroCable-" + hash;

            string profileXml;
            if (string.IsNullOrEmpty(cached.Pass))
            {
                profileXml = $@"<?xml version=""1.0""?><WLANProfile xmlns=""http://www.microsoft.com/networking/WLAN/profile/v1""><name>{System.Security.SecurityElement.Escape(profileName)}</name><SSIDConfig><SSID><name>{System.Security.SecurityElement.Escape(cached.Ssid)}</name></SSID></SSIDConfig><connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security><authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption></security></MSM></WLANProfile>";
            }
            else
            {
                profileXml = $@"<?xml version=""1.0""?><WLANProfile xmlns=""http://www.microsoft.com/networking/WLAN/profile/v1""><name>{System.Security.SecurityElement.Escape(profileName)}</name><SSIDConfig><SSID><name>{System.Security.SecurityElement.Escape(cached.Ssid)}</name></SSID></SSIDConfig><connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security><authEncryption><authentication>WPA2PSK</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption><sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{System.Security.SecurityElement.Escape(cached.Pass)}</keyMaterial></sharedKey></security></MSM></WLANProfile>";
            }

            string xmlPath = Path.Combine(Path.GetTempPath(), "zerocable-cache-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                await File.WriteAllTextAsync(xmlPath, profileXml, new UTF8Encoding(false));
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = "netsh", UseShellExecute = false,
                        RedirectStandardOutput = true, RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    process.StartInfo.ArgumentList.Add("wlan");
                    process.StartInfo.ArgumentList.Add("add");
                    process.StartInfo.ArgumentList.Add("profile");
                    process.StartInfo.ArgumentList.Add("filename=" + xmlPath);
                    process.StartInfo.ArgumentList.Add("user=current");
                    process.Start();
                    string stdout = await process.StandardOutput.ReadToEndAsync();
                    string stderr = await process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    if (process.ExitCode != 0 && !stdout.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                    {
                        // Le profil peut déjà exister : on tente la connexion même si add a refusé.
                        Debug.WriteLine("[CACHE-WLAN] " + stdout + " " + stderr);
                    }
                }

                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = "netsh", UseShellExecute = false,
                        RedirectStandardOutput = true, RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    process.StartInfo.ArgumentList.Add("wlan");
                    process.StartInfo.ArgumentList.Add("connect");
                    process.StartInfo.ArgumentList.Add("name=" + profileName);
                    process.StartInfo.ArgumentList.Add("ssid=" + cached.Ssid);
                    process.Start();
                    await process.WaitForExitAsync();
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException("Windows n'a pas pu lancer la connexion au Wi-Fi enregistré.");
                }
            }
            finally { try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { } }

            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                string active = await Task.Run(() => GetCurrentWifiName());
                if (string.Equals(active, cached.Ssid, StringComparison.OrdinalIgnoreCase))
                    return;
                await Task.Delay(250);
            }
            throw new TimeoutException("Impossible de rejoindre le Wi-Fi enregistré « " + cached.Ssid + " ».");
        }

        static void StartAutoDiscovery()
        {
            if (_isSearching) return;
            _isSearching = true;

            new Thread(() => {
                while (_isSearching) {
                    try {
                        string wifiName = GetCurrentWifiName();
                        _form.BeginInvoke(new Action(() => {
                            _status.Text = $"Réseau : {wifiName} | Recherche de ZeroCable...";
                            _status.ForeColor = Color.Orange;
                            _manualIpBox.Visible = true;
                            _manualConnectBtn.Visible = true;
                        }));

                        string foundHost = null;
                        int foundPort = 8080;

                        // Ne pas tester les anciennes IP enregistrées : elles peuvent appartenir
                        // à un autre appareil. La recherche manuelle utilise uniquement le réseau actif.
                        string[] commonHosts = {
                            "192.168.43.1", "192.168.43.2", "192.168.43.100",
                            "10.0.0.1", "10.0.0.2", "10.0.0.10",
                            "10.130.62.1", "10.130.62.2", "10.130.62.100",
                            "172.20.10.1", "172.20.10.2", "192.168.42.1", "192.168.42.129"
                        };

                        if (foundHost == null && _isSearching) {
                            foreach (string candidate in commonHosts) {
                                if (!_isSearching) break;
                                if (CheckIp(candidate, 8080)) { foundHost = candidate; break; }
                            }
                        }

                        // Scanner chaque réseau IPv4 privé actif, pas seulement la première interface.
                        if (foundHost == null && _isSearching) {
                            var networks = new List<string>();
                            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces()) {
                                if (ni.OperationalStatus != OperationalStatus.Up ||
                                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                                try {
                                    foreach (UnicastIPAddressInformation info in ni.GetIPProperties().UnicastAddresses) {
                                        IPAddress address = info.Address;
                                        if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                                        byte[] b = address.GetAddressBytes();
                                        bool privateAddress = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                                        if (!privateAddress || b[3] == 0 || b[3] == 255) continue;
                                        string prefix = $"{b[0]}.{b[1]}.{b[2]}";
                                        if (!networks.Contains(prefix)) networks.Add(prefix);
                                    }
                                } catch { }
                            }

                            foreach (string subnet in networks) {
                                if (!_isSearching || foundHost != null) break;
                                Parallel.For(1, 255, new ParallelOptions { MaxDegreeOfParallelism = 40 }, (i, state) => {
                                    if (!_isSearching || foundHost != null) { state.Stop(); return; }
                                    string candidate = subnet + "." + i;
                                    if (CheckIp(candidate, 8080)) {
                                        lock (typeof(Program)) {
                                            if (foundHost == null) { foundHost = candidate; foundPort = 8080; }
                                        }
                                        state.Stop();
                                    }
                                });
                            }
                        }

                        if (foundHost != null && _isSearching) {
                            _isSearching = false;
                            SaveIpToMemory(foundHost, foundPort);
                            LoadPage(foundHost, foundPort);
                            return;
                        }

                        if (_isSearching) {
                            _form.BeginInvoke(new Action(() => {
                                _status.Text = $"Réseau : {wifiName} | Téléphone non détecté";
                                _status.ForeColor = Color.OrangeRed;
                                _manualIpBox.Visible = true;
                                _manualConnectBtn.Visible = true;
                                _retryBtn.Visible = true;
                            }));
                            // Une seule recherche automatique par lancement : l'utilisateur peut relancer ou saisir l'adresse.
                            _isSearching = false;
                        }
                    } catch (Exception ex) {
                        try {
                            _form.BeginInvoke(new Action(() => {
                                _status.Text = "Recherche réseau impossible : " + ex.Message;
                                _manualIpBox.Visible = true;
                                _manualConnectBtn.Visible = true;
                                _retryBtn.Visible = true;
                            }));
                        } catch { }
                        _isSearching = false;
                    }
                }
            }) { IsBackground = true }.Start();
        }

        static bool CheckIp(string host, int port)
        {
            try
            {
                using (var response = _discoveryHttpClient.GetAsync($"http://{host}:{port}/").GetAwaiter().GetResult())
                {
                    // Vérifier la page d’accueil réelle : compatible avec les anciennes APK
                    // qui ne possèdent pas nécessairement la route /ping.
                    return response.IsSuccessStatusCode;
                }
            }
            catch (OperationCanceledException) { return false; }
            catch (HttpRequestException) { return false; }
            catch (SocketException) { return false; }
            catch { return false; }
        }

        // Attend la confirmation WebView2 : le scanner ne se ferme qu'après le chargement réel.
        static async Task<bool> LoadPageAndWaitAsync(string host, int port)
        {
            LoadPage(host, port);
            for (int attempt = 0; attempt < 300; attempt++)
            {
                if (_form == null || _form.IsDisposed) return false;
                if (_phonePageConnected) return true;
                if (_retryBtn != null && _retryBtn.Visible) return false;
                await Task.Delay(100);
            }

            if (_status != null && !_status.IsDisposed)
            {
                _status.Text = "Délai dépassé : la page du téléphone ne s'est pas ouverte. Vous pouvez réessayer.";
                _status.ForeColor = Color.OrangeRed;
            }
            return false;
        }

        static void LoadPage(string host, int port)
        {
            // La détection du téléphone et de son IP suffit à fermer la fenêtre webcam.
            // Cela couvre aussi les détections UDP et l'enregistrement automatique.
            PhoneQrHotspotScanner.NotifyPhoneDetected(host, port);
            _isSearching = false;
            if (_form == null || _form.IsDisposed) return;

            _connectedPort = port;
            _form.BeginInvoke(new Action(() => {
                string requestedUrl = $"http://{host}:{port}/";
                // UDP, /register, QR et reconnexion peuvent signaler le même téléphone.
                // Une seule navigation WebView2 est autorisée pour cette URL à la fois.
                if (string.Equals(_pendingNavigationUrl, requestedUrl, StringComparison.OrdinalIgnoreCase))
                    return;
                if (_phonePageConnected && _web?.Source != null &&
                    string.Equals(_web.Source.AbsoluteUri, requestedUrl, StringComparison.OrdinalIgnoreCase))
                    return;
                _pendingNavigationUrl = requestedUrl;
                _status.Text = $"Adresse détectée : {host}:{port} — vérification de la connexion…";
                _status.ForeColor = Color.Orange;
                // La détection seule ne confirme pas que le téléphone est accessible.
                // Ne jamais retirer le QR ni la saisie IP avant le chargement réussi.
                _phonePageConnected = false;
                _loadingPanel.Visible = true;
                _web.Visible = false;
                // Le QR du PC n'est utile que dans le mode où le PC fournit le hotspot.
                // En mode normal, ne pas afficher un panneau QR vide pendant la connexion.
                _qrPanel.Visible = _pcHotspotMode;
                _manualIpBox.Visible = true;
                _manualConnectBtn.Visible = true;
                _retryBtn.Visible = false;
                if (_qrFallbackTimer != null) _qrFallbackTimer.Stop();
                Interlocked.Exchange(ref _connectionClaimed, 1);

                string url = requestedUrl;
                _form.Text = "ZeroCable — " + host;
                try {
                    if (_web != null && _web.CoreWebView2 != null) {
                        _web.CoreWebView2.Navigate(url);
                    } else {
                        Task.Run(async () => {
                            for (int retries = 0; retries < 20 && (_web == null || _web.CoreWebView2 == null); retries++)
                                await Task.Delay(500);
                            if (_web?.CoreWebView2 != null && !_form.IsDisposed)
                                _form.BeginInvoke(new Action(() => _web.CoreWebView2.Navigate(url)));
                            else if (!_form.IsDisposed)
                                _form.BeginInvoke(new Action(() => {
                                    _status.Text = "WebView2 ne répond pas. Redémarrez ZeroCable.";
                                    _status.ForeColor = Color.OrangeRed;
                                    _manualIpBox.Visible = true;
                                    _manualConnectBtn.Visible = true;
                                }));
                        });
                    }
                } catch (Exception ex) {
                    _status.Text = "Erreur de navigation : " + ex.Message;
                    _manualIpBox.Visible = true;
                    _manualConnectBtn.Visible = true;
                }
            }));
        }
    }
}
