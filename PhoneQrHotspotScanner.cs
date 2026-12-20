using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenCvSharp;
using OpenCvSharp.Extensions;

namespace ZeroCable
{
    internal sealed class PhoneQrConnection
    {
        public string Ip { get; set; }
        public int Port { get; set; }
        public string Ssid { get; init; }
        public string Password { get; init; }
        public string Name { get; init; }
        public string DeviceId { get; init; }
        public string Signature { get; init; }
    }

    internal sealed class PhoneQrHotspotScanner : Form
    {
        private readonly PictureBox _preview;
        private readonly Panel _previewHost;
        private int _framePostPending;
        private readonly Label _status;
        private readonly Button _permissionButton;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Func<PhoneQrConnection, Task<bool>> _connected;
        private static PhoneQrHotspotScanner _activeScanner;
        private bool _connecting;

        private PhoneQrHotspotScanner(Func<PhoneQrConnection, Task<bool>> connected)
        {
            _connected = connected;
            Text = "ZeroCable — Scanner le QR du téléphone";
            // Fenêtre compacte de scan : conserver une petite caméra à l’écran.
            Width = 430;
            Height = 390;
            MinimumSize = new System.Drawing.Size(400, 350);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(18, 24, 38);

            // Aperçu réduit pour limiter le travail de rendu et la mémoire vidéo.
            _previewHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            _preview = new PictureBox {
                Size = new System.Drawing.Size(360, 270),
                BackColor = Color.Black,
                SizeMode = PictureBoxSizeMode.Zoom,
                Anchor = AnchorStyles.None
            };
            _previewHost.Controls.Add(_preview);
            _previewHost.Resize += (s, e) => FitPreviewToHost(360, 270);
            var bottomPanel = new Panel {
                Dock = DockStyle.Bottom,
                Height = 104,
                BackColor = Color.FromArgb(18, 24, 38)
            };
            _status = new Label {
                Dock = DockStyle.Top,
                Height = 62,
                Text = "Placez le QR ZeroCable du téléphone devant la webcam.",
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(0, 240, 255),
                BackColor = Color.FromArgb(18, 24, 38),
                Font = new Font("Segoe UI", 10, FontStyle.Bold)
            };
            _permissionButton = new Button {
                Dock = DockStyle.Bottom,
                Height = 38,
                Text = "AUTORISATION ET PARAMÈTRES DE LA WEBCAM",
                FlatStyle = FlatStyle.Flat,
                FlatAppearance = { BorderSize = 0, MouseOverBackColor = Color.FromArgb(25, 52, 78), MouseDownBackColor = Color.FromArgb(42, 42, 76) },
                ForeColor = Color.FromArgb(230, 248, 255),
                BackColor = Color.FromArgb(13, 27, 48),
                Font = new Font("Segoe UI Semibold", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false
            };
            _permissionButton.Paint += (sender, args) =>
            {
                Graphics g = args.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle r = _permissionButton.ClientRectangle;
                r.Width -= 2;
                r.Height -= 2;
                using (var path = new GraphicsPath())
                using (var pen = new Pen(Color.FromArgb(175, 0, 205, 255), 1.2f))
                {
                    int d = 14;
                    path.AddArc(r.Left, r.Top, d, d, 180, 90);
                    path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                    path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                    path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                }
                using (var accent = new Pen(Color.FromArgb(190, 0, 220, 255), 2f))
                    g.DrawLine(accent, 14, 10, 14, r.Height - 10);
            };
            _permissionButton.Click += (s, e) => OpenCameraPrivacySettings();
            bottomPanel.Controls.Add(_status);
            bottomPanel.Controls.Add(_permissionButton);
            Controls.Add(_previewHost);
            Controls.Add(bottomPanel);
            Shown += async (s, e) => { FitPreviewToHost(360, 270); await ScanLoopAsync(_stop.Token); };
            FormClosing += (s, e) => _stop.Cancel();
            FormClosed += (s, e) => {
                _stop.Cancel();
                _stop.Dispose();
                var old = _preview.Image;
                _preview.Image = null;
                old?.Dispose();
            };
        }

        public static void ShowScanner(IWin32Window owner, Func<PhoneQrConnection, Task<bool>> connected)
        {
            using (var form = new PhoneQrHotspotScanner(connected))
            {
                _activeScanner = form;
                try { form.ShowDialog(owner); }
                finally { if (ReferenceEquals(_activeScanner, form)) _activeScanner = null; }
            }
        }

        /// <summary>
        /// Tente une reconnexion silencieuse au dernier téléphone jumelé.
        /// La caméra n'est jamais ouverte. Le callback doit confirmer le chargement WebView2.
        /// </summary>
        internal static async Task<bool> TryAutoConnectAsync(Func<PhoneQrConnection, Task<bool>> connected)
        {
            CachedConnection cached = ConnectionCache.Load();
            PhoneQrConnection connection = ConnectionCache.ToConnection(cached);
            if (connection == null) return false;

            try
            {
                Debug.WriteLine("[AUTO-CACHE] Tentative vers " + connection.Name + " (" + connection.Ssid + ")");
                using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
                {
                    await ConnectToPhoneAsync(connection, cancellation.Token).ConfigureAwait(false);
                }

                bool pageOpened = connected == null || await connected(connection).ConfigureAwait(false);
                if (pageOpened)
                {
                    // Le callback vient de confirmer LoadPageAndWaitAsync(connection.Ip, connection.Port).
                    // On persiste donc l'IP effectivement utilisée, pas l'IP potentiellement périmée du QR.
                    ConnectionCache.Save(new CachedConnection
                    {
                        Ssid = connection.Ssid,
                        Password = connection.Password,
                        DeviceId = connection.DeviceId,
                        Signature = connection.Signature,
                        Port = connection.Port,
                        Ip = connection.Ip,
                        Name = connection.Name
                    });
                    Debug.WriteLine("[AUTO-CACHE] Reconnexion réussie : " + connection.Ip + ":" + connection.Port);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AUTO-CACHE] Échec, retour à la découverte normale : " + ex.GetBaseException().Message);
            }

            return false;
        }


        // Appelé dès que ZeroCable a identifié le téléphone et son IP, même si
        // la détection vient du beacon UDP ou du serveur d'enregistrement plutôt que du QR.
        public static void NotifyPhoneDetected(string host, int port)
        {
            var scanner = _activeScanner;
            if (scanner == null || scanner.IsDisposed || !scanner.IsHandleCreated) return;
            try
            {
                scanner.BeginInvoke(new Action(() =>
                {
                    if (scanner.IsDisposed) return;
                    scanner._status.Text = $"Téléphone détecté : {host}:{port}. Fermeture du scanner…";
                    scanner._stop.Cancel();
                    scanner.Close();
                }));
            }
            catch { }
        }

        private async Task ScanLoopAsync(CancellationToken cancellationToken)
        {
            // Le QR est d'abord capturé puis la caméra est libérée AVANT
            // toute connexion Wi-Fi/réseau : la webcam ne reste pas ouverte
            // pendant que Windows rejoint le hotspot du téléphone.
            while (!cancellationToken.IsCancellationRequested && !IsDisposed)
            {
                PhoneQrConnection connection = null;
                try
                {
                    SetStatus("Ouverture rapide de la webcam…");
                    connection = await Task.Run(() =>
                    {
                        // DirectShow démarre généralement plus vite sur Windows que
                        // le backend automatique. Repli sur MSMF puis backend par défaut.
                        using (var camera = new VideoCapture(0, VideoCaptureAPIs.DSHOW))
                        {
                            if (!camera.IsOpened())
                            {
                                camera.Release();
                                camera.Open(0, VideoCaptureAPIs.MSMF);
                            }
                            if (!camera.IsOpened())
                            {
                                camera.Release();
                                camera.Open(0);
                            }
                            if (!camera.IsOpened())
                                throw new IOException("Webcam inaccessible ou déjà utilisée.");

                            // Capture réduite : moins de charge CPU/GPU sur les PC modestes.
                            // Le QR reste lisible à 480×360 si le téléphone est placé à bonne distance.
                            camera.Set(VideoCaptureProperties.FrameWidth, 480);
                            camera.Set(VideoCaptureProperties.FrameHeight, 360);
                            // 30 FPS rend l'aperçu nettement plus fluide. Le pilote garde
                            // une file minimale : on ne saute plus 7 images sur 8, ce qui
                            // limitait artificiellement l'affichage à quelques images/seconde.
                            camera.Set(VideoCaptureProperties.Fps, 30);
                            camera.Set(VideoCaptureProperties.BufferSize, 1);

                            using (var frame = new Mat())
                            {
                                int frameIndex = 0;
                                Task<PhoneQrConnection> qrTask = null;

                                while (!cancellationToken.IsCancellationRequested && !IsDisposed)
                                {
                                    if (!camera.Grab())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        Thread.Sleep(5);
                                        continue;
                                    }

                                    if (!camera.Retrieve(frame) || frame.Empty())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        continue;
                                    }

                                    // L'aperçu est actualisé à chaque image capturée.
                                    // PostFrame n'autorise qu'une image UI en attente.
                                    if (Volatile.Read(ref _framePostPending) == 0)
                                        PostFrame(BitmapConverter.ToBitmap(frame));

                                    // La lecture QR est déportée sur une copie de l'image :
                                    // elle ne bloque plus la capture ni l'animation de l'aperçu.
                                    // Une seule détection tourne à la fois pour limiter le CPU.
                                    if (qrTask != null && qrTask.IsCompleted)
                                    {
                                        PhoneQrConnection detected = qrTask.GetAwaiter().GetResult();
                                        qrTask = null;
                                        if (detected != null)
                                            return detected; // Libère immédiatement la caméra.
                                    }

                                    if (qrTask == null && (frameIndex++ % 3) == 0)
                                    {
                                        Mat qrFrame = frame.Clone();
                                        qrTask = Task.Run(() =>
                                        {
                                            using (qrFrame)
                                            using (var detector = new QRCodeDetector())
                                            {
                                                string payload = detector.DetectAndDecode(qrFrame, out Point2f[] points);
                                                if (string.IsNullOrWhiteSpace(payload))
                                                    return null;

                                                if (!TryParsePayload(payload, out PhoneQrConnection parsed, out string error))
                                                {
                                                    SetStatus("QR non reconnu : " + error);
                                                    return null;
                                                }
                                                return parsed;
                                            }
                                        });
                                    }
                                }

                                // Ne pas abandonner une copie d'image ni son traitement en cours.
                                if (qrTask != null)
                                {
                                    try
                                    {
                                        PhoneQrConnection detected = await qrTask.ConfigureAwait(false);
                                        if (detected != null) return detected;
                                    }
                                    catch (OperationCanceledException) { }
                                }
                                return null;
                            }
                        }
                    }, cancellationToken).ConfigureAwait(true);

                    if (connection == null || cancellationToken.IsCancellationRequested || IsDisposed)
                        return;

                    _connecting = true;
                    SetStatus("QR lu. Caméra fermée. Connexion au hotspot « " + connection.Ssid + " »…");

                    // À ce point, le bloc using de la webcam est déjà terminé.
                    await ConnectToPhoneAsync(connection, cancellationToken).ConfigureAwait(true);

                    if (!cancellationToken.IsCancellationRequested && !IsDisposed)
                    {
                        BeginInvoke(new Action(() => _ = CompleteConnectionAsync(connection)));
                    }
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested || IsDisposed) return;
                    _connecting = false;
                    string detail = ex.GetBaseException()?.Message ?? ex.Message;
                    SetStatus((connection == null ? "Échec du scan : " : "Connexion impossible : ") +
                        detail + " | Nouvelle tentative automatique dans 2 secondes…");
                    try
                    {
                        await Task.Delay(2000, cancellationToken).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        private async Task CompleteConnectionAsync(PhoneQrConnection connection)
        {
            if (IsDisposed || _stop.IsCancellationRequested) return;

            try
            {
                _status.Text = "QR reconnu. Connexion établie, ouverture de ZeroCable…";
                _status.ForeColor = Color.FromArgb(0, 240, 255);

                bool pageOpened = _connected == null || await _connected(connection);
                if (IsDisposed) return;

                if (pageOpened)
                {
                    // Sauvegarder après succès WebView2 avec l'adresse réellement ouverte.
                    ConnectionCache.Save(new CachedConnection
                    {
                        Ssid = connection.Ssid,
                        Password = connection.Password,
                        DeviceId = connection.DeviceId,
                        Signature = connection.Signature,
                        Port = connection.Port,
                        Ip = connection.Ip,
                        Name = connection.Name
                    });
                    _status.Text = "Téléphone connecté. Fermeture du scanner…";
                    DialogResult = DialogResult.OK;
                    _stop.Cancel();
                    Close();
                    return;
                }

                // Le QR était valide, mais la page n'est pas encore utilisable :
                // garder la fenêtre ouverte et reprendre le scan au lieu de la bloquer.
                _connecting = false;
                _status.Text = "QR lu, mais ZeroCable n'est pas encore accessible. Vous pouvez réessayer le scan.";
                _status.ForeColor = Color.OrangeRed;
                await Task.Delay(350);
                if (!IsDisposed && !_stop.IsCancellationRequested)
                    await ScanLoopAsync(_stop.Token);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                _connecting = false;
                _status.Text = "Erreur de connexion : " + ex.GetBaseException().Message;
                _status.ForeColor = Color.OrangeRed;
                await Task.Delay(350);
                if (!IsDisposed && !_stop.IsCancellationRequested)
                    await ScanLoopAsync(_stop.Token);
            }
        }

        private void OpenCameraPrivacySettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:privacy-webcam") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus("Impossible d'ouvrir les paramètres Windows : " + ex.Message);
            }
        }

        private void FitPreviewToHost(int frameWidth, int frameHeight)
        {
            if (_previewHost == null || _preview == null) return;
            int availableWidth = Math.Max(1, _previewHost.ClientSize.Width);
            int availableHeight = Math.Max(1, _previewHost.ClientSize.Height);
            double scale = Math.Min(1.0, Math.Min(
                (double)availableWidth / frameWidth,
                (double)availableHeight / frameHeight));
            int width = Math.Max(1, (int)Math.Round(frameWidth * scale));
            int height = Math.Max(1, (int)Math.Round(frameHeight * scale));
            _preview.Size = new System.Drawing.Size(width, height);
            _preview.Location = new System.Drawing.Point(
                Math.Max(0, (availableWidth - width) / 2),
                Math.Max(0, (availableHeight - height) / 2));
        }

        private void PostFrame(Bitmap bitmap)
        {
            if (IsDisposed || !IsHandleCreated) { bitmap.Dispose(); return; }

            // Keep at most one pending UI frame so old images cannot build up
            // in the message queue and make the preview appear delayed or offset.
            if (Interlocked.Exchange(ref _framePostPending, 1) != 0)
            {
                bitmap.Dispose();
                return;
            }

            try
            {
                BeginInvoke(new Action(() => {
                    try
                    {
                        if (IsDisposed) { bitmap.Dispose(); return; }
                        Image previous = _preview.Image;
                        _preview.Image = bitmap;
                        previous?.Dispose();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _framePostPending, 0);
                    }
                }));
            }
            catch
            {
                bitmap.Dispose();
                Interlocked.Exchange(ref _framePostPending, 0);
            }
        }

        private void SetStatus(string message)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() => { if (!IsDisposed) _status.Text = message; })); }
            catch { }
        }

        private static bool TryParsePayload(string payload, out PhoneQrConnection connection, out string error)
        {
            connection = null;
            error = "format attendu : zerocable://connect?did=…&port=…&ssid=…&pass=…&name=…";
            if (!Uri.TryCreate(payload.Trim(), UriKind.Absolute, out Uri uri) ||
                !string.Equals(uri.Scheme, "zerocable", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, "connect", StringComparison.OrdinalIgnoreCase))
                return false;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int split = part.IndexOf('=');
                if (split <= 0) continue;
                string key = Uri.UnescapeDataString(part.Substring(0, split).Replace("+", " "));
                string value = Uri.UnescapeDataString(part.Substring(split + 1).Replace("+", " "));
                values[key] = value;
            }

            values.TryGetValue("ip", out string ipText);
            values.TryGetValue("port", out string portText);
            values.TryGetValue("ssid", out string ssid);
            values.TryGetValue("pass", out string password);
            values.TryGetValue("name", out string name);
            values.TryGetValue("deviceId", out string deviceId);
            values.TryGetValue("did", out string did);
            if (string.IsNullOrWhiteSpace(deviceId)) deviceId = did;
            values.TryGetValue("signature", out string signature);

            // Nouveau QR : did identifie le téléphone ; son IP sera résolue après
            // connexion au hotspot via le beacon UDP. Ancien QR : ip reste accepté.
            IPAddress ip = null;
            if (!string.IsNullOrWhiteSpace(ipText) &&
                (!IPAddress.TryParse(ipText, out ip) || !IsPrivateIPv4(ip)))
            { error = "adresse IP privée invalide."; return false; }
            if (!int.TryParse(portText, out int port) || port < 1 || port > 65535)
            { error = "port invalide."; return false; }
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                error = "identifiant du téléphone absent (did).";
                return false;
            }
            if (deviceId.Length > 128)
            { error = "identifiant du téléphone trop long."; return false; }
            if (string.IsNullOrWhiteSpace(ssid) || ssid.Length > 32)
            { error = "nom du hotspot absent ou invalide."; return false; }
            // Un mot de passe vide signifie un hotspot ouvert.
            // Si un mot de passe est fourni, on exige une clé WPA2 valide.
            if (!string.IsNullOrEmpty(password) && (password.Length < 8 || password.Length > 63))
            { error = "mot de passe WPA2 invalide (8 à 63 caractères requis), ou laissez-le vide pour un réseau ouvert."; return false; }

            connection = new PhoneQrConnection {
                Ip = ip?.ToString(), Port = port, Ssid = ssid,
                Password = password, Name = string.IsNullOrWhiteSpace(name) ? "Téléphone" : name,
                DeviceId = deviceId, Signature = string.IsNullOrWhiteSpace(signature) ? deviceId : signature
            };
            error = null;
            return true;
        }

        private static bool IsPrivateIPv4(IPAddress ip)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        private static async Task ConnectToPhoneAsync(PhoneQrConnection info, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
                throw new InvalidOperationException("La connexion automatique au Wi-Fi est disponible sous Windows.");

            // Si Windows est déjà connecté au hotspot indiqué par le QR,
            // ne pas interrompre la connexion ni recréer inutilement le profil.
            string currentSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
            bool alreadyConnected = string.Equals(currentSsid, info.Ssid, StringComparison.OrdinalIgnoreCase);

            // Profil Wi-Fi persistant : ne jamais le supprimer/recréer à chaque scan.
            // Le nom est dérivé du SSID ; un mot de passe modifié déclenche une tentative
            // de connexion puis un seul remplacement du profil en cas d'échec.
            string ssidKey;
            using (SHA256 sha = SHA256.Create())
                ssidKey = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(info.Ssid)))
                    .Replace("-", "").Substring(0, 12);
            string profileName = "ZeroCable-" + ssidKey;

            if (!alreadyConnected)
            {
                bool profileExists = await WlanProfileExistsAsync(profileName, cancellationToken).ConfigureAwait(false);
                if (!profileExists)
                    await InstallWlanProfileAsync(profileName, info, cancellationToken).ConfigureAwait(false);

                try
                {
                    await RunNetshAsync(new[] { "wlan", "connect", "name=" + profileName, "ssid=" + info.Ssid }, cancellationToken).ConfigureAwait(false);
                    await WaitForSsidAsync(info.Ssid, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
                catch when (profileExists && !cancellationToken.IsCancellationRequested)
                {
                    // Le mot de passe du hotspot a pu changer : actualiser une seule fois
                    // le profil ZeroCable correspondant à ce SSID, puis retenter.
                    await InstallWlanProfileAsync(profileName, info, cancellationToken, replaceExisting: true).ConfigureAwait(false);
                    await RunNetshAsync(new[] { "wlan", "connect", "name=" + profileName, "ssid=" + info.Ssid }, cancellationToken).ConfigureAwait(false);
                    await WaitForSsidAsync(info.Ssid, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
            }

            // PRIORITÉ 1 : l'adresse présente dans le QR. Dès que le hotspot est rejoint,
            // tester directement cette IP sans interroger d'abord netsh/la passerelle.
            // Cela évite plusieurs secondes de délai lorsque l'IP QR est déjà correcte.
            if (!string.IsNullOrWhiteSpace(info.Ip))
            {
                if (await TryConnectTcpOnceAsync(info.Ip, info.Port, cancellationToken).ConfigureAwait(false))
                {
                    Debug.WriteLine("[FAST-CONNECT] IP du QR joignable : " + info.Ip);
                    return;
                }

                Debug.WriteLine("[FAST-CONNECT] IP QR indisponible, recherche de la passerelle.");
            }

            // PRIORITÉ 2 : passerelle du hotspot, utile si l'IP du QR est absente ou périmée.
            string gateway = await GetWifiGatewayForSsidAsync(info.Ssid, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(gateway) &&
                !string.Equals(gateway, info.Ip, StringComparison.OrdinalIgnoreCase) &&
                await TryConnectTcpOnceAsync(gateway, info.Port, cancellationToken).ConfigureAwait(false))
            {
                info.Ip = gateway;
                Debug.WriteLine("[FAST-CONNECT] Serveur trouvé directement sur la passerelle : " + gateway);
                return;
            }

            // PRIORITÉ 3 : beacon UDP avec DeviceId, puis scan du sous-réseau uniquement
            // si les deux adresses directes n'ont pas répondu.
            string discoveredUrl = null;
            if (string.IsNullOrWhiteSpace(info.Ip) ||
                !await TryConnectTcpOnceAsync(info.Ip, info.Port, cancellationToken).ConfigureAwait(false))
            {
                discoveredUrl = await Program.FindPhoneByDeviceIdAsync(info.DeviceId, 4).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(discoveredUrl))
                    discoveredUrl = await Program.FindPhoneOnCurrentWifiAsync(info.Port, 8).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(discoveredUrl))
                    discoveredUrl = await Program.FindPhoneByDeviceIdAsync(info.DeviceId, 4).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(discoveredUrl))
            {
                if (!Uri.TryCreate(discoveredUrl, UriKind.Absolute, out Uri discoveredUri) ||
                    discoveredUri.Scheme != Uri.UriSchemeHttp ||
                    !IPAddress.TryParse(discoveredUri.Host, out IPAddress discoveredIp) ||
                    !IsPrivateIPv4(discoveredIp))
                    throw new InvalidOperationException("Le téléphone a annoncé une adresse IP invalide.");

                info.Ip = discoveredIp.ToString();
                info.Port = discoveredUri.Port;
                if (await TryConnectTcpOnceAsync(info.Ip, info.Port, cancellationToken).ConfigureAwait(false))
                {
                    Debug.WriteLine("[FAST-CONNECT] Téléphone retrouvé par découverte : " + info.Ip);
                    return;
                }
            }

            throw new TimeoutException("Le QR a été lu, mais aucune adresse du téléphone ne répond sur le port " +
                info.Port + ". Vérifiez que le serveur ZeroCable est démarré.");

        }

        private static async Task<bool> TryConnectTcpOnceAsync(string host, int port, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            try
            {
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync(host, port)
                        .WaitAsync(TimeSpan.FromMilliseconds(700), cancellationToken).ConfigureAwait(false);
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is SocketException || ex is TimeoutException)
            {
                Debug.WriteLine("[FAST-CONNECT] " + host + ":" + port + " : " + ex.Message);
                return false;
            }
        }

        private static async Task<bool> WlanProfileExistsAsync(string profileName, CancellationToken cancellationToken)
        {
            try
            {
                await RunNetshAsync(new[] { "wlan", "show", "profile", "name=" + profileName }, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch { return false; }
        }

        private static async Task InstallWlanProfileAsync(string profileName, PhoneQrConnection info,
            CancellationToken cancellationToken, bool replaceExisting = false)
        {
            string profilePath = Path.Combine(Path.GetTempPath(), "zerocable-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                string xml = BuildWlanProfileXml(profileName, info.Ssid, info.Password);
                await File.WriteAllTextAsync(profilePath, xml, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                if (replaceExisting)
                {
                    try { await RunNetshAsync(new[] { "wlan", "delete", "profile", "name=" + profileName }, cancellationToken).ConfigureAwait(false); }
                    catch { }
                }
                await RunNetshAsync(new[] { "wlan", "add", "profile", "filename=" + profilePath, "user=current" }, cancellationToken).ConfigureAwait(false);
            }
            finally { try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { } }
        }

        private static async Task WaitForSsidAsync(string ssid, TimeSpan timeout, CancellationToken cancellationToken)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                if (string.Equals(await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false), ssid, StringComparison.OrdinalIgnoreCase))
                    return;
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Windows n'a pas réussi à rejoindre le hotspot « " + ssid + " ».");
        }

        private static async Task<string> GetWifiGatewayForSsidAsync(string expectedSsid, CancellationToken cancellationToken)
        {
            try
            {
                // Vérifier le SSID avant de lire les passerelles : un autre adaptateur
                // Wi-Fi actif ne doit jamais fournir l'adresse d'un ancien réseau.
                string connectedSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
                if (!string.Equals(connectedSsid, expectedSsid, StringComparison.OrdinalIgnoreCase))
                    return null;

                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 ||
                        ni.OperationalStatus != OperationalStatus.Up) continue;
                    var props = ni.GetIPProperties();
                    foreach (GatewayIPAddressInformation gateway in props.GatewayAddresses)
                    {
                        IPAddress ip = gateway.Address;
                        if (ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateIPv4(ip))
                            return ip.ToString();
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Debug.WriteLine("[FAST-CONNECT] Gateway lookup : " + ex.Message); }
            return null;
        }

        private static async Task<bool> WaitForTcpServerAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using (var client = new TcpClient())
                    {
                        await client.ConnectAsync(host, port).WaitAsync(TimeSpan.FromMilliseconds(350), cancellationToken).ConfigureAwait(false);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is SocketException || ex is TimeoutException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) { }
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        /// <summary>
        /// Renvoie le SSID actuellement actif sur une interface Wi-Fi Windows.
        /// netsh conserve le libellé « SSID » même sur les éditions localisées.
        /// </summary>
        private static async Task<string> GetConnectedSsidAsync(CancellationToken cancellationToken)
        {
            var start = new ProcessStartInfo
            {
                FileName = "netsh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("wlan");
            start.ArgumentList.Add("show");
            start.ArgumentList.Add("interfaces");

            using (var process = Process.Start(start))
            {
                if (process == null) return null;
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                string output = (await stdout.ConfigureAwait(false)) + Environment.NewLine +
                                (await stderr.ConfigureAwait(false));

                foreach (string line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    int colon = trimmed.IndexOf(':');
                    if (colon <= 0) continue;
                    if (!string.Equals(trimmed.Substring(0, colon).Trim(), "SSID", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ssid = trimmed.Substring(colon + 1).Trim();
                    if (!string.IsNullOrWhiteSpace(ssid)) return ssid;
                }
            }

            return null;
        }

        /// <summary>
        /// Construit un profil WLAN Windows pour un hotspot ouvert ou protégé par WPA2.
        /// Les valeurs dynamiques sont échappées pour rester valides dans le XML.
        /// </summary>
        private static string BuildWlanProfileXml(string profileName, string ssid, string password)
        {
            if (string.IsNullOrWhiteSpace(ssid))
                throw new ArgumentException("Le SSID ne peut pas être vide.", nameof(ssid));

            string profileNameEscaped = SecurityElement.Escape(profileName ?? "ZeroCable-Phone");
            string ssidEscaped = SecurityElement.Escape(ssid);
            bool openNetwork = string.IsNullOrWhiteSpace(password);

            string securityXml;
            if (openNetwork)
            {
                securityXml = @"<authEncryption>
                    <authentication>open</authentication>
                    <encryption>none</encryption>
                    <useOneX>false</useOneX>
                </authEncryption>";
            }
            else
            {
                if (password.Length < 8 || password.Length > 63)
                    throw new ArgumentException("Le mot de passe WPA2 doit contenir entre 8 et 63 caractères.", nameof(password));

                string passwordEscaped = SecurityElement.Escape(password);
                securityXml = $@"<authEncryption>
                    <authentication>WPA2PSK</authentication>
                    <encryption>AES</encryption>
                    <useOneX>false</useOneX>
                </authEncryption>
                <sharedKey>
                    <keyType>passPhrase</keyType>
                    <protected>false</protected>
                    <keyMaterial>{passwordEscaped}</keyMaterial>
                </sharedKey>";
            }

            return $@"<?xml version=""1.0""?>
<WLANProfile xmlns=""http://www.microsoft.com/networking/WLAN/profile/v1"">
    <name>{profileNameEscaped}</name>
    <SSIDConfig>
        <SSID><name>{ssidEscaped}</name></SSID>
    </SSIDConfig>
    <connectionType>ESS</connectionType>
    <connectionMode>manual</connectionMode>
    <MSM>
        <security>
            {securityXml}
        </security>
    </MSM>
</WLANProfile>";
        }

        private static async Task RunNetshAsync(string[] args, CancellationToken cancellationToken)
        {
            var start = new ProcessStartInfo {
                FileName = "netsh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string arg in args) start.ArgumentList.Add(arg);

            using (var process = Process.Start(start))
            {
                if (process == null) throw new InvalidOperationException("Impossible de lancer netsh.");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                string output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(output) ? "Échec de la commande Wi-Fi Windows." : output.Trim());
            }
        }
    }
}
