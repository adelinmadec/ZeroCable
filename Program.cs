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
        
        // Dossier de téléchargement
        static string _downloadFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ZeroCable");

        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Directory.CreateDirectory(_downloadFolder); // S'assure que le dossier existe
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
                WindowState = FormWindowState.Maximized,
                FormBorderStyle = FormBorderStyle.None // On enlève la bordure Windows
            };

            // ==========================================
            // BARRE DE TITRE PERSONNALISÉE
            // ==========================================
            Panel titleBar = new Panel {
                Dock = DockStyle.Top,
                Height = 35,
                BackColor = Color.FromArgb(240, 240, 240), // Barre blanche/gris clair
                Padding = new Padding(0)
            };
            
            // Permet de déplacer la fenêtre en glissant la barre
            titleBar.MouseDown += (s, e) => {
                if (e.Button == MouseButtons.Left) {
                    NativeMethods.ReleaseCapture();
                    NativeMethods.SendMessage(_form.Handle, 0xA1, 0x2, 0);
                }
            };

            // Icône et texte à gauche
            Label titleLabel = new Label {
                Text = "  ⬛ ZeroCable",
                AutoSize = false,
                Width = 150,
                Dock = DockStyle.Left,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 9, FontStyle.Bold),
                ForeColor = Color.Black
            };
            titleLabel.MouseDown += (s, e) => {
                if (e.Button == MouseButtons.Left) {
                    NativeMethods.ReleaseCapture();
                    NativeMethods.SendMessage(_form.Handle, 0xA1, 0x2, 0);
                }
            };
            titleBar.Controls.Add(titleLabel);

            // Bouton Téléchargements
            Button btnDownloads = CreateTitleBarButton("⬇", Color.FromArgb(0, 120, 215), Color.White);
            btnDownloads.Dock = DockStyle.Right;
            btnDownloads.Click += (s, e) => {
                Process.Start("explorer.exe", _downloadFolder);
            };
            titleBar.Controls.Add(btnDownloads);

            // Bouton Fermer
            Button btnClose = CreateTitleBarButton("✕", Color.Transparent, Color.Black);
            btnClose.Dock = DockStyle.Right;
            btnClose.Click += (s, e) => _form.Close();
            btnClose.MouseEnter += (s, e) => btnClose.BackColor = Color.Red;
            btnClose.MouseLeave += (s, e) => btnClose.BackColor = Color.Transparent;
            titleBar.Controls.Add(btnClose);

            // Bouton Agrandir/Restaurer
            Button btnMax = CreateTitleBarButton("🗖", Color.Transparent, Color.Black);
            btnMax.Dock = DockStyle.Right;
            btnMax.Click += (s, e) => {
                _form.WindowState = _form.WindowState == FormWindowState.Maximized 
                    ? FormWindowState.Normal 
                    : FormWindowState.Maximized;
            };
            titleBar.Controls.Add(btnMax);

            // Bouton Réduire
            Button btnMin = CreateTitleBarButton("—", Color.Transparent, Color.Black);
            btnMin.Dock = DockStyle.Right;
            btnMin.Click += (s, e) => _form.WindowState = FormWindowState.Minimized;
            titleBar.Controls.Add(btnMin);

            // Ajout de la barre au formulaire
            _form.Controls.Add(titleBar);

            // ==========================================
            // CONTENU (WebView + Loading Panel)
            // ==========================================
            _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
            _form.Controls.Add(_web);
            _web.BringToFront(); // Assure que le WebView est bien sous la barre

            _loadingPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 24, 38) };
            
            _status = new Label {
                Text = "Initialisation...",
                Location = new Point(0, 200),
                Width = 800,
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
                _isSearching = false; // Stoppe le scan
                string rawIp = _manualIpBox.Text.Trim();
                if (string.IsNullOrEmpty(rawIp)) return;

                // Validation propre de l'IP/URL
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

            // ==========================================
            // INITIALISATION WEBVIEW
            // ==========================================
            _form.Load += async (s, e) => {
                try {
                    var env = await CoreWebView2Environment.CreateAsync(null, null, new CoreWebView2EnvironmentOptions {
                        AdditionalBrowserArguments = "--disable-features=msWebOOUI,msPdfOOUI"
                    });
                    await _web.EnsureCoreWebView2Async(env);
                    
                    _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    
                    // On force le téléchargement dans notre dossier dédié
                    _web.CoreWebView2.Profile.DefaultDownloadFolderPath = _downloadFolder;

                    _web.CoreWebView2.NavigationCompleted += (a, b) => {
                        if (b.IsSuccess) {
                            _loadingPanel.Visible = false;
                            _web.Visible = true;
                        } else {
                            _loadingPanel.Visible = true;
                            _web.Visible = false;
                            _status.Text = $"Erreur : {b.WebErrorStatus}";
                            _status.ForeColor = Color.Red;
                        }
                    };

                    // 👇 GESTION INTELLIGENTE DES TÉLÉCHARGEMENTS 👇
                    _web.CoreWebView2.DownloadStarting += (sender, args) =>
                    {
                        var downloadOperation = args.DownloadOperation;
                        bool isZeroCableZip = downloadOperation.Uri.Contains("/download_zip");

                        downloadOperation.StateChanged += (s2, e2) =>
                        {
                            if (downloadOperation.State != CoreWebView2DownloadState.Completed) return;

                            string finalPath = downloadOperation.ResultFilePath;
                            if (!isZeroCableZip || !finalPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return;

                            // Décompression du dossier ZeroCable
                            string extractPath = finalPath[..^4];
                            if (Directory.Exists(extractPath))
                                extractPath += "_" + DateTime.Now.ToString("HHmmss");

                            try
                            {
                                System.IO.Compression.ZipFile.ExtractToDirectory(finalPath, extractPath);
                                File.Delete(finalPath);

                                string safePath = System.Text.Json.JsonSerializer.Serialize(extractPath);
                                _web.CoreWebView2.ExecuteScriptAsync($"alert('📦 Dossier téléchargé et décompressé !\\n\\n' + {safePath});");
                            }
                            catch (Exception ex)
                            {
                                string safeMsg = System.Text.Json.JsonSerializer.Serialize(ex.Message);
                                _web.CoreWebView2.ExecuteScriptAsync($"alert('❌ Erreur de décompression : ' + {safeMsg});");
                            }
                        };
                    };
                    // 👆 FIN GESTION TÉLÉCHARGEMENTS 👆

                } catch (Exception ex) {
                    _status.Text = "Erreur WebView2 : " + ex.Message;
                    _status.ForeColor = Color.Red;
                }
            };
        }

        // Méthode utilitaire pour créer les boutons de la barre de titre
        static Button CreateTitleBarButton(string text, Color backColor, Color foreColor)
        {
            Button btn = new Button {
                Text = text,
                Width = 45,
                Height = 35,
                FlatStyle = FlatStyle.Flat,
                BackColor = backColor,
                ForeColor = foreColor,
                Font = new Font("Segoe UI", 10, FontStyle.Bold),
                TabStop = false,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }

        // ==========================================
        // LOGIQUE RÉSEAU (Corrigée)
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
                // Sécurité anti-blocage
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
                // On ne garde que les 15 dernières IPs max pour éviter un fichier géant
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

                        // 1. Vérifier les IPs connues
                        foreach (string knownIp in LoadKnownIps())
                        {
                            if (!_isSearching) break;
                            if (CheckIp(knownIp)) {
                                found = true; foundIp = knownIp; break;
                            }
                        }

                        // 2. Vérifier les IPs magiques (Hotspots classiques)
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

                        // 3. Scan complet du sous-réseau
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
                                // Parallélisation contrôlée pour ne pas surcharger le PC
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
                    var success = result.AsyncWaitHandle.WaitOne(250); // Timeout augmenté à 250ms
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
                        // Limite le nombre de tentatives pour éviter la boucle infinie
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

    // Classe utilitaire pour déplacer la fenêtre sans bordure
    public static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int SendMessage(IntPtr hWnd, int Msg, int wParam, int lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ReleaseCapture();
    }
}
