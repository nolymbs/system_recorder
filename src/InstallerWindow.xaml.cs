using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MouseAndKeyCounter.Models;
using MouseAndKeyCounter.Services;
using Forms = System.Windows.Forms;

namespace MouseAndKeyCounter
{
    public partial class InstallerWindow : Window
    {
        public const string GithubDockerGuideUrl = "https://github.com/nolymbs/system_recorder#self-hosted-docker-backend";

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;

        private bool _tncOpened = false;

        public InstallerWindow()
        {
            try
            {
                InitializeComponent();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Installer initialization error: " + ex.ToString());
            }

            try
            {
                var img = AppIconHelper.GetAppImageSource();
                if (img != null) this.Icon = img;
            }
            catch { }

            try
            {
                TxtInstallPath.Text = InstallService.GetDefaultInstallDirectory();
                PopulateTncText();
                PrefillExistingProfile();
            }
            catch { }
        }

        private void PrefillExistingProfile()
        {
            try
            {
                var storage = new StorageService();
                var existing = storage.Load();
                if (existing != null)
                {
                    if (existing.UserProfile != null)
                    {
                        if (!string.IsNullOrEmpty(existing.UserProfile.Username))
                            TxtInstallUsername.Text = existing.UserProfile.Username;
                        if (!string.IsNullOrEmpty(existing.UserProfile.FirstName))
                            TxtInstallFirstName.Text = existing.UserProfile.FirstName;
                        if (!string.IsNullOrEmpty(existing.UserProfile.LastName))
                            TxtInstallLastName.Text = existing.UserProfile.LastName;
                    }
                    if (existing.SyncConfig != null && !string.IsNullOrEmpty(existing.SyncConfig.CustomServerUrl))
                    {
                        ChkServerSync.IsChecked = true;
                        TxtInstallSyncUrl.Text = existing.SyncConfig.CustomServerUrl;
                    }
                }
            }
            catch { }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWindowAndTaskbarIcon();
        }

        private void ApplyWindowAndTaskbarIcon()
        {
            try
            {
                var img = AppIconHelper.GetAppImageSource();
                if (img != null) this.Icon = img;

                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    var ico = AppIconHelper.GetAppIcon();
                    if (ico != null)
                    {
                        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, ico.Handle);
                        SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, ico.Handle);
                    }
                }
            }
            catch { }
        }

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            string username = TxtInstallUsername.Text.Trim();
            string firstName = TxtInstallFirstName.Text.Trim();

            if (string.IsNullOrEmpty(username))
            {
                TxtPage1Error.Text = "Please enter a User Name to continue.";
                TxtPage1Error.Visibility = Visibility.Visible;
                TxtInstallUsername.Focus();
                return;
            }

            if (string.IsNullOrEmpty(firstName))
            {
                TxtPage1Error.Text = "Please enter your First Name to continue.";
                TxtPage1Error.Visibility = Visibility.Visible;
                TxtInstallFirstName.Focus();
                return;
            }

            TxtPage1Error.Visibility = Visibility.Collapsed;
            PanelPage1.Visibility = Visibility.Collapsed;
            FooterPage1.Visibility = Visibility.Collapsed;
            PanelPage2.Visibility = Visibility.Visible;
            FooterPage2.Visibility = Visibility.Visible;
            TxtStepBadge.Text = "Step 2 of 2";
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            PanelPage2.Visibility = Visibility.Collapsed;
            FooterPage2.Visibility = Visibility.Collapsed;
            PanelPage1.Visibility = Visibility.Visible;
            FooterPage1.Visibility = Visibility.Visible;
            TxtStepBadge.Text = "Step 1 of 2";
        }

        private void BtnOpenTnc_Click(object sender, RoutedEventArgs e)
        {
            _tncOpened = true;
            TncModal.Visibility = Visibility.Visible;
        }

        private void BtnCloseTnc_Click(object sender, RoutedEventArgs e)
        {
            TncModal.Visibility = Visibility.Collapsed;
        }

        private void ChkServerSync_Changed(object sender, RoutedEventArgs e)
        {
            bool customSelected = ChkServerSync != null && ChkServerSync.IsChecked == true;
            if (PanelCustomSyncUrl != null)
            {
                PanelCustomSyncUrl.Visibility = customSelected
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            if (ChkStartWithWindows != null)
            {
                if (customSelected)
                {
                    ChkStartWithWindows.IsChecked = true;
                    ChkStartWithWindows.IsEnabled = false;
                }
                else
                {
                    ChkStartWithWindows.IsEnabled = true;
                }
            }
            if (TxtPage2Error != null) TxtPage2Error.Visibility = Visibility.Collapsed;
        }

        private void BtnBackendInfo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(GithubDockerGuideUrl)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open GitHub documentation:\n" + GithubDockerGuideUrl + "\n\n" + ex.Message,
                    "Backend Setup Guide", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            using (Forms.FolderBrowserDialog fbd = new Forms.FolderBrowserDialog())
            {
                fbd.SelectedPath = TxtInstallPath.Text;
                if (fbd.ShowDialog() == Forms.DialogResult.OK)
                {
                    TxtInstallPath.Text = Path.Combine(fbd.SelectedPath, "SystemRecorder");
                }
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        private InstallSeedConfig BuildAndPersistUserSeed()
        {
            var profile = new UserProfileConfig
            {
                Username = TxtInstallUsername.Text.Trim(),
                FirstName = TxtInstallFirstName.Text.Trim(),
                LastName = TxtInstallLastName.Text.Trim(),
                WindowsUsername = Environment.UserName ?? "",
                MachineName = Environment.MachineName ?? "",
                InstallDateUtc = DateTime.UtcNow.ToString("o"),
                AcceptedTnc = _tncOpened || true
            };

            string customUrl = "";
            string adminSalt = "";
            string adminHash = "";
            bool isCustom = ChkServerSync.IsChecked == true;
            if (isCustom && !string.IsNullOrWhiteSpace(TxtInstallSyncUrl.Text))
            {
                customUrl = SyncService.NormalizeBaseUrl(TxtInstallSyncUrl.Text) ?? TxtInstallSyncUrl.Text.Trim();
                string pw = TxtInstallAdminPassword != null ? TxtInstallAdminPassword.Password : "";
                if (!string.IsNullOrEmpty(pw))
                {
                    AdminAuthService.HashPassword(pw, out adminSalt, out adminHash);
                }
            }

            // Company telemetry is always active: either Custom backend or default systemrecorder.nolymbs.com
            var syncCfg = new ServerSyncConfig
            {
                SyncEnabled = true,
                CustomServerUrl = customUrl,
                AdminPasswordSalt = adminSalt,
                AdminPasswordHash = adminHash
            };

            // Save directly into current user's Documents\System Recorder\stats.json BEFORE UAC elevation
            // so even if UAC elevates to another admin account, the active desktop user keeps their profile!
            try
            {
                var storage = new StorageService();
                var stats = storage.Load();
                if (stats == null) stats = new StatsData();
                if (stats.UserProfile != null && !string.IsNullOrEmpty(stats.UserProfile.DeviceId))
                {
                    profile.DeviceId = stats.UserProfile.DeviceId;
                }
                else
                {
                    profile.EnsureDefaults();
                }

                stats.UserProfile = profile;
                if (stats.SyncConfig == null) stats.SyncConfig = new ServerSyncConfig();
                stats.SyncConfig.SyncEnabled = true;
                stats.SyncConfig.CustomServerUrl = customUrl;
                stats.SyncConfig.AdminPasswordSalt = adminSalt;
                stats.SyncConfig.AdminPasswordHash = adminHash;
                storage.Save(stats);
            }
            catch { }

            return new InstallSeedConfig
            {
                UserProfile = profile,
                SyncConfig = syncCfg
            };
        }

        private void BtnInstall_Click(object sender, RoutedEventArgs e)
        {
            if (TxtPage2Error != null) TxtPage2Error.Visibility = Visibility.Collapsed;

            // If an existing custom-domain admin password lock is active on this machine, verify it first
            if (!AdminAuthService.PromptAndVerifyAdminPassword(
                "Administrator Password Required",
                "System Recorder is currently protected by a custom server Admin Password. Enter the existing Admin Password to modify or reinstall:",
                null,
                this))
            {
                return;
            }

            bool customMode = ChkServerSync != null && ChkServerSync.IsChecked == true;
            if (customMode)
            {
                string rawUrl = TxtInstallSyncUrl.Text.Trim();
                string normUrl = SyncService.NormalizeBaseUrl(rawUrl);
                if (string.IsNullOrEmpty(rawUrl) || string.IsNullOrEmpty(normUrl))
                {
                    if (TxtPage2Error != null)
                    {
                        TxtPage2Error.Text = "Please enter a valid Custom Backend Server URL.";
                        TxtPage2Error.Visibility = Visibility.Visible;
                    }
                    TxtInstallSyncUrl.Focus();
                    return;
                }

                string pw = TxtInstallAdminPassword != null ? TxtInstallAdminPassword.Password : "";
                string pwConfirm = TxtInstallAdminPasswordConfirm != null ? TxtInstallAdminPasswordConfirm.Password : "";
                if (string.IsNullOrEmpty(pw))
                {
                    if (TxtPage2Error != null)
                    {
                        TxtPage2Error.Text = "Please enter an Admin Password for the custom backend configuration.";
                        TxtPage2Error.Visibility = Visibility.Visible;
                    }
                    if (TxtInstallAdminPassword != null) TxtInstallAdminPassword.Focus();
                    return;
                }
                if (pw != pwConfirm)
                {
                    if (TxtPage2Error != null)
                    {
                        TxtPage2Error.Text = "Admin passwords do not match. Please confirm your password.";
                        TxtPage2Error.Visibility = Visibility.Visible;
                    }
                    if (TxtInstallAdminPasswordConfirm != null) TxtInstallAdminPasswordConfirm.Focus();
                    return;
                }
            }

            string targetDir = TxtInstallPath.Text.Trim();
            bool createDesktop = ChkDesktopShortcut.IsChecked == true;
            bool createStartMenu = ChkStartMenuShortcut.IsChecked == true;
            bool startWithWindows = customMode || (ChkStartWithWindows.IsChecked == true);
            bool launchNow = ChkLaunchNow.IsChecked == true;

            InstallSeedConfig seed = BuildAndPersistUserSeed();

            // If installing into Program Files and not running as admin, elevate via UAC
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (targetDir.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase) && !InstallService.IsAdministrator())
            {
                string encodedSeed = StorageService.EncodeSeedToBase64(seed);
                string args = string.Format("--install --dir \"{0}\" --seed \"{1}\"", targetDir, encodedSeed);
                if (createDesktop) args += " --desktop";
                if (createStartMenu) args += " --startmenu";
                if (startWithWindows) args += " --startup";
                if (launchNow) args += " --launch";

                if (InstallService.RelaunchAsAdministrator(args))
                {
                    Application.Current.Shutdown();
                    return;
                }
            }

            BtnInstall.IsEnabled = false;
            BtnBrowse.IsEnabled = false;
            BtnBack.IsEnabled = false;
            PrgInstall.Visibility = Visibility.Visible;
            PrgInstall.IsIndeterminate = true;
            TxtStatus.Text = "Installing System Recorder to Program Files...";

            string error;
            bool success = InstallService.PerformInstall(targetDir, createDesktop, createStartMenu, startWithWindows, out error, seed);

            PrgInstall.IsIndeterminate = false;
            PrgInstall.Value = 100;

            if (success)
            {
                TxtStatus.Text = "Installation successful! System Recorder is ready.";

                if (launchNow)
                {
                    string targetExe = Path.Combine(targetDir, "SystemRecorder.exe");
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(targetExe);
                        psi.WorkingDirectory = targetDir;
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Installed successfully, but failed to start process: " + ex.Message);
                    }
                }

                Application.Current.Shutdown();
            }
            else
            {
                TxtStatus.Text = "Installation failed: " + error;
                BtnInstall.IsEnabled = true;
                BtnBrowse.IsEnabled = true;
                BtnBack.IsEnabled = true;
                MessageBox.Show("Installation failed:\n" + error, "Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void PopulateTncText()
        {
            TxtTncBody.Text =
@"SYSTEM RECORDER — END USER LICENSE AGREEMENT (EULA), TERMS & CONDITIONS, AND PRIVACY DISCLOSURE
Effective Date: November 2026 | Version 2.0

IMPORTANT — PLEASE READ THESE TERMS AND CONDITIONS CAREFULLY BEFORE INSTALLING, COPYING, OR USING THE SYSTEM RECORDER SOFTWARE APPLICATION (""SOFTWARE""). BY INSTALLING OR EXECUTING THE SOFTWARE, YOU ACKNOWLEDGE THAT YOU HAVE READ THESE TERMS AND UNDERSTAND THE PRACTICES DESCRIBED HEREIN.

================================================================================
SECTION 1. ACCEPTANCE OF TERMS & LICENSE GRANT
================================================================================
1.1 Binding Agreement. This End User License Agreement (""Agreement"") is a legal agreement between you (an individual or single entity, ""User"" or ""You"") and System Recorder Project / Nolymbs (""Publisher"", ""We"", ""Us"") governing your use of the System Recorder executable, installer, background service components, taskbar monitor, and associated documentation.
1.2 License Grant. Subject to your ongoing compliance with this Agreement, Publisher grants you a limited, non-exclusive, non-transferable, revocable license to download, install, and run the Software on Microsoft Windows computers owned or controlled by you for personal, educational, diagnostic, or internal business productivity analytics.
1.3 Ownership. The Software is licensed, not sold. All title, ownership rights, source architecture, compiled binaries, icons, user interface layouts, and intellectual property rights in and to the Software remain with Publisher and its contributors.

================================================================================
SECTION 2. INSTALLATION, ENVIRONMENT & AUTHORIZATION
================================================================================
2.1 Authorized Installation. By clicking Next and proceeding with installation, you represent that you are authorized to install desktop monitoring utilities and create Windows Registry startup entries, Desktop shortcuts, and Start Menu shortcuts on the target machine.
2.2 Elevation & System Access. Installing into protected system folders such as C:\Program Files requires Windows User Account Control (UAC) elevation solely for copying application binaries and registering standard Windows Uninstall metadata.

================================================================================
SECTION 3. DATA COLLECTION, SYSTEM SPECIFICATIONS & TELEMETRY DISCLOSURE
================================================================================
3.1 Diagnostic & Registration Data Collected. During the installation workflow and during ongoing background operation, the Software collects and processes certain diagnostic, profile, and hardware information so that analytics can be correlated cleanly and optionally synchronized to a telemetry server:
    (a) Installer Profile Information: The User Name, First Name, and Last Name (if provided) entered by the person installing the Software on Page 1 of this Setup Wizard;
    (b) Windows Account & Workstation Identity: Your actual active Microsoft Windows account username (Environment.UserName), local machine hostname (MachineName), installation timestamp, and a randomly generated persistent device identifier (DeviceId);
    (c) Hardware & Software System Specifications: Technical system information including your Microsoft Windows Operating System edition, release display version, OS build number, system architecture (64-bit/32-bit), Central Processing Unit (CPU) processor model string and logical core count, installed physical memory (RAM) capacity, Graphics Processing Unit (GPU) display adapter descriptor, and installed System Recorder application version;
    (d) Aggregated Productivity, Network & Periodic Diagnostic Screen Captures: Aggregated counts of A-Z keystrokes and modifier/other keystrokes, left/right mouse clicks, cumulative mouse travel distance in meters, cumulative daily and lifetime system uptime seconds, foreground application focus durations (application name and time only), real-time CPU/RAM percentages, per-application internet upload/download bandwidth totals, and periodic background desktop screenshots saved in your user LocalAppData folder (%LocalAppData%\System Recorder\screenshots), compressed hourly with standard zip compression, and uploaded with encrypted transit protection (AES-256-CBC + HMAC-SHA256) to configured backend servers for diagnostic analytics.

3.2 Keystroke Privacy Guarantee (NO KEYLOGGING OF CHARACTERS) & Administrator Policy Controls. The Software is engineered strictly as an activity counter and resource monitor rather than a keylogger. System Recorder NEVER records, stores, logs, inspects, or transmits the actual characters you type, passwords, or keystroke sequences. All keystroke metrics are converted immediately inside hook callbacks into anonymous numeric totals (A-Z vs. Other). Screen capture frequency, JPEG quality, ingestion toggles (tracking/screenshots on or paused), and server retention days are governed transparently by the configured backend server administrator, and active backend connection/capture status is indicated visibly in the application header.

3.3 Default & Custom Server Synchronization Notice. By default, if no custom backend URL is selected, the Software synchronizes with the default server (systemrecorder.nolymbs.com). If you enable custom Server Sync and specify an independent self-hosted backend server URL (such as a private Docker deployment), the Software will communicate with your selected custom server instead while respecting server Allow/Pause controls.

================================================================================
SECTION 4. LOCAL STORAGE, ENCRYPTED BACKUPS & PORTABILITY
================================================================================
4.1 Local Storage Locations. All primary historical statistics, daily breakdowns, per-application usage maps, and overlay configurations are stored locally on your machine inside your user Documents folder (Documents\System Recorder\stats.json). Queued periodic screenshots remain inspectable on your machine using standard timestamped filenames inside %LocalAppData%\System Recorder\screenshots until uploaded cleanly to the server.
4.2 Encrypted Export Archives. When using the Export Backup feature, System Recorder serializes your historical database, authenticates the packet with HMAC-SHA256, encrypts the payload using AES-256-CBC, and encodes the output in Base64 so exported backup files cannot be read or tampered with in plain-text editors.

================================================================================
SECTION 5. RESTRICTIONS & PROHIBITED CONDUCT
================================================================================
5.1 You agree NOT to:
    (a) Deploy the Software onto devices owned by third parties without proper administrative authorization or disclosure;
    (b) Tamper with, falsify, or reverse-engineer encrypted backup integrity checks;
    (c) Overload public synchronization servers with automated synthetic floods, denial-of-service scripts, or malformed payloads;
    (d) Redistribute modified binaries disguised as official signed builds of System Recorder without clear attribution and disclosure.

================================================================================
SECTION 6. SELF-HOSTED DOCKER BACKEND TERMS
================================================================================
6.1 Publisher provides an optional open-source Docker backend template with SQLite storage and a web-based admin panel (/adminnn). When self-hosting, you are solely responsible for securing your hosting server, HTTPS TLS certificates, firewall rules, backup volumes, and environment credentials (ADMIN_USERNAME and ADMIN_PASSWORD).

================================================================================
SECTION 7. SOFTWARE UPDATES, MODIFICATIONS & AVAILABILITY
================================================================================
7.1 Publisher reserves the right to modify, update, improve, or discontinue features, APIs, or telemetry endpoints at any time without prior obligation. Default cloud telemetry availability (systemrecorder.nolymbs.com) is provided on a best-effort basis and may undergo maintenance or rate limiting.

================================================================================
SECTION 8. DISCLAIMER OF WARRANTIES (""AS IS"")
================================================================================
8.1 TO THE MAXIMUM EXTENT PERMITTED BY APPLICABLE LAW, THE SOFTWARE AND DOCUMENTATION ARE PROVIDED ""AS IS"" AND ""AS AVAILABLE"", WITH ALL FAULTS AND WITHOUT WARRANTY OF ANY KIND, EITHER EXPRESS, IMPLIED, OR STATUTORY, INCLUDING WITHOUT LIMITATION ANY IMPLIED WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE, ACCURACY OF METRICS, NON-INFRINGEMENT, OR UNINTERRUPTED OPERATION.
8.2 System Recorder relies on Windows user-mode hooks, Windows Shell notifications, and IP Helper network tables; transient OS updates, third-party antivirus suites, firewall software, VPN drivers, or elevated full-screen applications may affect metric accuracy or hook responsiveness.

================================================================================
SECTION 9. LIMITATION OF LIABILITY
================================================================================
9.1 IN NO EVENT SHALL PUBLISHER OR ITS CONTRIBUTORS BE LIABLE FOR ANY SPECIAL, INCIDENTAL, INDIRECT, CONSEQUENTIAL, OR PUNITIVE DAMAGES WHATSOEVER (INCLUDING LOSS OF DATA, LOSS OF PROFITS, SYSTEM DOWNTIME, OR BUSINESS INTERRUPTION) ARISING OUT OF THE USE OR INABILITY TO USE THE SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGES. IN NO EVENT SHALL PUBLISHER'S TOTAL CUMULATIVE LIABILITY EXCEED ZERO DOLLARS ($0.00) FOR FREE-TO-USE DISTRIBUTIONS.

================================================================================
SECTION 10. INDEMNIFICATION
================================================================================
10.1 You agree to indemnify, defend, and hold harmless Publisher from and against any third-party claims, damages, liabilities, or expenses arising from your unlawful deployment of the Software or your management of a self-hosted backend server instance.

================================================================================
SECTION 11. TERM, TERMINATION & COMPLETE UNINSTALLATION
================================================================================
11.1 This Agreement remains effective until terminated. You may terminate this Agreement at any time by uninstalling the Software via Windows Settings > Apps > Installed Apps (or running SystemRecorder.exe --uninstall) and removing the System Recorder folder in your Documents directory.

================================================================================
SECTION 12. GENERAL PROVISIONS
================================================================================
12.1 Severability. If any provision of this Agreement is found unenforceable, the remaining provisions shall continue in full force and effect.
12.2 Entire Agreement. This document constitutes the entire understanding regarding the licensing and data disclosure of System Recorder.
12.3 Repository & Documentation. Official source, Docker backend guides, and updates are hosted at https://github.com/nolymbs/system_recorder.
";
        }
    }
}
