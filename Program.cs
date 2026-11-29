using System;
using System.Drawing;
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

namespace ZeroCable
{
    static class Program
    {
        static Form _form;
        static WebView2 _web;
        static Label _status;
        static Panel _loadingPanel;
        static TextBox _manualIpBox;
        static Button _manualConnectBtn;

        static volatile bool _isSearching = false;
        static string _configFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroCable_IPs.txt");
        static string _downloadFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ZeroCable");

        // Bouton et Panneau
        static Button _floatBtn;
        static DateTime _mouseDownTime;
        static bool _isDragging = false;
        static Point _dragStartPoint = new Point(0, 0);

        static Panel _downloadPanel;
        static ListBox _downloadList;
        static Button _btnOpenFolder;
        static bool _isDownloadPanelOpen = false;

        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(_downloadFolder);
            BuildUI();
            StartAutoDiscovery();
            Application.Run(_form);
        }

        static void BuildUI()
        {
            _form = new Form {
                Text = "ZeroCable",
                Width = 800,
                Height = 600,
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = Color.FromArgb(18, 24, 38),
                WindowState = FormWindowState.Maximized
            };

            _loadingPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 24, 38) };

            _status = new Label {
                Text = "Initialisation...",
                Location = new Point(0, 200),
                Width = Screen.PrimaryScreen.Bounds.Width,
                Height = 50,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(0, 240, 255),
                Font = new Font("Segoe UI", 16, FontStyle.Bold)
            };

            _manualIpBox = new TextBox {
                Location = new Point(250, 300),
                Width = 200,
                Font = new Font("Segoe UI", 12),
                Visible = false
            };

            _manualConnectBtn = new Button {
                Text = "Connexion Manuelle",
                Location = new Point(460, 298),
                Width = 150,
                Height = 30,
                BackColor = Color.Orange,
                ForeColor = Color.Black,
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                Visible = false
            };

            _manualConnectBtn.Click += (s, e) => {
                _isSearching = false;
                string rawIp = _manualIpBox.Text.Trim();
                if (string.IsNullOrEmpty(rawIp)) return;

                if (!rawIp.Contains("://")) rawIp = "http://" + rawIp;
                if (Uri.TryCreate(rawIp, UriKind.Absolute, out var uri)) {
                    SaveIpToMemory(uri.Host);
                    LoadPage(uri.Host);
                } else {
                    MessageBox.Show("Adresse IP invalide.", "Erreur", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            _loadingPanel.Controls.Add(_status);
            _loadingPanel.Controls.Add(_manualIpBox);
            _loadingPanel.Controls.Add(_manualConnectBtn);
            _form.Controls.Add(_loadingPanel);
            _loadingPanel.BringToFront();

            _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
            _form.Controls.Add(_web);
            _web.BringToFront();

            // ==========================================
            // BOUTON FLOTTANT
            // ==========================================
            _floatBtn = new Button {
                Text = "⬇",
                Size = new Size(45, 45),
                Location = new Point(20, 20),
                BackColor = Color.FromArgb(0, 120, 215),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 16, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Visible = false
            };
            _floatBtn.FlatAppearance.BorderSize = 0;
            _floatBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(0, 90, 180);

            _floatBtn.MouseDown += (s, e) => {
                if (e.Button == MouseButtons.Left) {
                    _mouseDownTime = DateTime.Now;
                    _dragStartPoint = e.Location;
                    _isDragging = false;
                }
            };

            _floatBtn.MouseMove += (s, e) => {
                if (e.Button == MouseButtons.Left) {
                    if ((DateTime.Now - _mouseDownTime).TotalMilliseconds > 300) {
                        _isDragging = true;
                        _floatBtn.Left = e.X + _floatBtn.Left - _dragStartPoint.X;
                        _floatBtn.Top = e.Y + _floatBtn.Top - _dragStartPoint.Y;
                    }
                }
            };

            _floatBtn.MouseUp += (s, e) => {
                if (e.Button == MouseButtons.Left) {
                    if (!_isDragging && (DateTime.Now - _mouseDownTime).TotalMilliseconds < 300) {
                        ToggleDownloadPanel();
                    }
                    _isDragging = false;
                }
            };

            // ==========================================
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
                    var env = await CoreWebView2Environment.CreateAsync(null, null);
                    await _web.EnsureCoreWebView2Async(env);

                    _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    _web.CoreWebView2.Settings.IsStatusBarEnabled = false;

                    _web.Controls.Add(_floatBtn);
                    _floatBtn.BringToFront();

                    _web.CoreWebView2.NavigationCompleted += (a, b) => {
                        if (b.IsSuccess) {
                            _loadingPanel.Visible = false;
                            _web.Visible = true;
                            _floatBtn.Visible = true;
                            _floatBtn.BringToFront();
                        } else {
                            _loadingPanel.Visible = true;
                            _web.Visible = false;
                            _status.Text = $"Erreur : {b.WebErrorStatus}";
                            _status.ForeColor = Color.Red;
                        }
                    };

                    // Clic sur un lien de téléchargement (fichiers ou dossiers depuis le téléphone)
                    _web.CoreWebView2.NewWindowRequested += (sender, args) => {
                        args.Handled = true;
                        TriggerHttpDownload(args.Uri);
                    };

                    _web.CoreWebView2.DownloadStarting += (sender, args) => {
                        args.Cancel = true;
                        TriggerHttpDownload(args.DownloadOperation.Uri);
                    };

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

        // ==========================================
        // TÉLÉCHARGEMENT DEPUIS LE TÉLÉPHONE (fichiers ET dossiers ZIP)
        // → TOUJOURS dans _downloadFolder (Downloads\ZeroCable)
        // ==========================================
        static async void TriggerHttpDownload(string url)
        {
            // 1) Nom provisoire à partir du dernier segment de l'URL
            string fileName = null;
            try
            {
                var uri = new Uri(url);
                string lastSegment = Path.GetFileName(uri.AbsolutePath);
                if (!string.IsNullOrWhiteSpace(lastSegment))
                    fileName = Uri.UnescapeDataString(lastSegment);
            }
            catch { }

            // 2) Détecter un téléchargement de dossier (ZIP)
            bool looksLikeFolder =
                url.IndexOf("download_zip", StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("folder",      StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("dossier",     StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("directory",   StringComparison.OrdinalIgnoreCase) >= 0 ||
                url.IndexOf("zip",         StringComparison.OrdinalIgnoreCase) >= 0;

            // 3) Nom par défaut si l'URL n'en fournit pas
            if (string.IsNullOrWhiteSpace(fileName) || !fileName.Contains("."))
            {
                fileName = (looksLikeFolder ? "Dossier_" : "Fichier_")
                           + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip";
            }
            else if (looksLikeFolder && !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                fileName += ".zip";
            }

            // 4) Nettoyage des caractères interdits Windows
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');

            string fullPath = Path.Combine(_downloadFolder, fileName);
            int index = -1;

            _form.BeginInvoke(new Action(() => {
                index = _downloadList.Items.Add($"[0%] {fileName} (connexion...)");
                _downloadList.TopIndex = _downloadList.Items.Count - 1;
                if (!_isDownloadPanelOpen) ToggleDownloadPanel();
            }));

            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(30);

                    using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                    {
                        response.EnsureSuccessStatusCode();

                        // 5) Priorité au nom fourni par le serveur (Content-Disposition)
                        var cd = response.Content.Headers.ContentDisposition;
                        if (cd != null && !string.IsNullOrWhiteSpace(cd.FileName))
                        {
                            string serverName = cd.FileName.Trim('"');
                            foreach (char c in Path.GetInvalidFileNameChars())
                                serverName = serverName.Replace(c, '_');

                            if (!string.IsNullOrWhiteSpace(serverName))
                            {
                                if (looksLikeFolder && !serverName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                                    serverName += ".zip";

                                fileName = serverName;
                                fullPath = Path.Combine(_downloadFolder, fileName);

                                _form.BeginInvoke(new Action(() => {
                                    if (index >= 0 && index < _downloadList.Items.Count)
                                        _downloadList.Items[index] = $"[0%] {fileName}";
                                }));
                            }
                        }

                        // 6) Téléchargement avec progression
                        var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                        var canReportProgress = totalBytes != -1;

                        using (var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        using (var stream = await response.Content.ReadAsStreamAsync())
                        {
                            byte[] buffer = new byte[8192];
                            long totalRead = 0;
                            int read;

                            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                            {
                                await fileStream.WriteAsync(buffer, 0, read);
                                totalRead += read;

                                if (canReportProgress)
                                {
                                    int progress = (int)((decimal)totalRead / (decimal)totalBytes * 100m);
                                    _form.BeginInvoke(new Action(() => {
                                        if (index >= 0 && index < _downloadList.Items.Count) {
                                            _downloadList.Items[index] = $"[{progress}%] {fileName}";
                                            _downloadList.Invalidate();
                                        }
                                    }));
                                }
                            }
                        }
                    }
                }

                // 7) Terminé : le ZIP reste intact dans _downloadFolder
                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count) {
                        _downloadList.Items[index] = $"[Terminé] {fileName} → {_downloadFolder}";
                        _downloadList.Invalidate();
                    }
                }));
            }
            catch (Exception ex)
            {
                _form.BeginInvoke(new Action(() => {
                    if (index >= 0 && index < _downloadList.Items.Count) {
                        _downloadList.Items[index] = $"[Erreur] {fileName} : {ex.Message}";
                        _downloadList.Invalidate();
                    }
                }));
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
            _isDownloadPanelOpen = !_isDownloadPanelOpen;
            _downloadPanel.Visible = _isDownloadPanelOpen;
            if (_isDownloadPanelOpen) {
                _downloadPanel.BringToFront();
                _downloadList.Invalidate();
            }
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
            List<string> ips = new List<string>();
            if (File.Exists(_configFile))
            {
                foreach (string line in File.ReadAllLines(_configFile))
                {
                    if (!string.IsNullOrWhiteSpace(line) && !ips.Contains(line.Trim()))
                        ips.Add(line.Trim());
                }
            }
            return ips;
        }

        static void SaveIpToMemory(string ip)
        {
            List<string> ips = LoadKnownIps();
            if (!ips.Contains(ip))
            {
                ips.Add(ip);
                if (ips.Count > 15) ips.RemoveAt(0);
                File.WriteAllLines(_configFile, ips);
            }
        }

        static void StartAutoDiscovery()
        {
            if (_isSearching) return;
            _isSearching = true;

            new Thread(() => {
                while (_isSearching) {
                    try
                    {
                        string wifiName = GetCurrentWifiName();
                        _form.BeginInvoke(new Action(() => {
                            _status.Text = $"WiFi: {wifiName} | Recherche du téléphone...";
                            _status.ForeColor = Color.Orange;
                        }));

                        bool found = false;
                        string foundIp = null;

                        foreach (string knownIp in LoadKnownIps())
                        {
                            if (!_isSearching) break;
                            if (CheckIp(knownIp)) {
                                found = true; foundIp = knownIp; break;
                            }
                        }

                        if (!found && _isSearching)
                        {
                            string[] magicIps = new string[] {
                                "192.168.43.1", "192.168.43.2", "192.168.43.100",
                                "10.0.0.1", "10.0.0.2", "10.0.0.10",
                                "10.130.62.1", "10.130.62.2", "10.130.62.100",
                                "172.20.10.1", "172.20.10.2",
                                "192.168.42.1", "192.168.42.129"
                            };

                            foreach (string magicIp in magicIps)
                            {
                                if (!_isSearching) break;
                                if (CheckIp(magicIp)) {
                                    found = true; foundIp = magicIp; break;
                                }
                            }
                        }

                        if (!found && _isSearching)
                        {
                            string localIp = "";
                            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces()) {
                                if (ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback) {
                                    foreach (UnicastIPAddressInformation ip in ni.GetIPProperties().UnicastAddresses) {
                                        if (ip.Address.AddressFamily == AddressFamily.InterNetwork) {
                                            localIp = ip.Address.ToString(); break;
                                        }
                                    }
                                }
                                if (!string.IsNullOrEmpty(localIp)) break;
                            }

                            if (!string.IsNullOrEmpty(localIp))
                            {
                                string subnet = localIp.Substring(0, localIp.LastIndexOf('.'));
                                Parallel.For(1, 255, new ParallelOptions { MaxDegreeOfParallelism = 50 }, (i, state) => {
                                    if (!_isSearching) { state.Stop(); return; }
                                    if (!found) {
                                        string testIp = subnet + "." + i;
                                        if (CheckIp(testIp)) {
                                            lock (typeof(Program)) {
                                                if (!found) { found = true; foundIp = testIp; state.Stop(); }
                                            }
                                        }
                                    }
                                });
                            }
                        }

                        if (found && foundIp != null) {
                            _isSearching = false;
                            SaveIpToMemory(foundIp);
                            LoadPage(foundIp);
                        } else if (_isSearching) {
                            _form.BeginInvoke(new Action(() => {
                                _status.Text = $"WiFi: {wifiName} | Entrez l'IP manuellement :";
                                _status.ForeColor = Color.Red;
                                _manualIpBox.Visible = true;
                                _manualConnectBtn.Visible = true;
                            }));
                        }
                    }
                    catch { }
                    if (_isSearching) Thread.Sleep(2000);
                }
            }) { IsBackground = true }.Start();
        }

        static bool CheckIp(string ip) {
            if (!_isSearching) return false;
            try {
                using (TcpClient client = new TcpClient()) {
                    var result = client.BeginConnect(ip, 8080, null, null);
                    var success = result.AsyncWaitHandle.WaitOne(250);
                    if (success && client.Connected) {
                        client.EndConnect(result);
                        return true;
                    }
                }
            } catch { }
            return false;
        }

        static void LoadPage(string ip)
        {
            _isSearching = false;
            if (_form == null || _form.IsDisposed) return;

            _form.BeginInvoke(new Action(() => {
                string wifiName = GetCurrentWifiName();
                _status.Text = $"Connecté sur {wifiName} ({ip}) ! Chargement...";
                _status.ForeColor = Color.LimeGreen;
                _manualIpBox.Visible = false;
                _manualConnectBtn.Visible = false;

                string url = $"http://{ip}:8080/";
                _form.Text = "ZeroCable - " + ip;

                try {
                    if (_web != null && _web.CoreWebView2 != null) {
                        _web.CoreWebView2.Navigate(url);
                    } else {
                        int retries = 0;
                        Task.Run(async () => {
                            while (retries < 10 && (_web == null || _web.CoreWebView2 == null)) {
                                await Task.Delay(500);
                                retries++;
                            }
                            if (_web?.CoreWebView2 != null) {
                                _form.BeginInvoke(new Action(() => _web.CoreWebView2.Navigate(url)));
                            }
                        });
                    }
                } catch (Exception ex) {
                    _status.Text = "Erreur : " + ex.Message;
                }
            }));
        }
    }
}
