using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MouseAndKeyCounter.Installer
{
    public class SetupForm : Form
    {
        private TextBox txtPath;
        private CheckBox chkDesktopShortcut;
        private CheckBox chkStartMenuShortcut;
        private CheckBox chkStartWithWindows;
        private CheckBox chkLaunchNow;
        private Button btnInstall;
        private Button btnCancel;
        private ProgressBar progressBar;
        private Label lblStatus;
        private bool isFinished = false;

        public SetupForm()
        {
            InitializeUi();
        }

        private void InitializeUi()
        {
            this.Text = "Mouse and Key Press Counter Setup";
            this.Size = new Size(520, 480);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = true;
            this.BackColor = Color.FromArgb(24, 25, 28);
            this.ForeColor = Color.FromArgb(240, 240, 240);
            this.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            // Try load icon
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppIcon"))
                {
                    if (stream != null)
                    {
                        this.Icon = new Icon(stream);
                    }
                }
            }
            catch { }

            // Header Banner Panel
            Panel pnlHeader = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(520, 90),
                BackColor = Color.FromArgb(31, 33, 37)
            };

            Label lblTitle = new Label
            {
                Text = "Mouse and Key Press Counter",
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = Color.White,
                Location = new Point(24, 18),
                AutoSize = true
            };

            Label lblSub = new Label
            {
                Text = "Personal Keystroke & Mouse Click Analytics for Windows",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
                ForeColor = Color.FromArgb(53, 202, 164),
                Location = new Point(25, 48),
                AutoSize = true
            };

            pnlHeader.Controls.Add(lblTitle);
            pnlHeader.Controls.Add(lblSub);
            this.Controls.Add(pnlHeader);

            // Install Path Label
            Label lblPath = new Label
            {
                Text = "Destination Folder:",
                Location = new Point(24, 108),
                AutoSize = true,
                ForeColor = Color.FromArgb(180, 184, 192)
            };
            this.Controls.Add(lblPath);

            // Default install path: %LOCALAPPDATA%\Programs\MouseAndKeyCounter
            string defaultFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "MouseAndKeyCounter");

            txtPath = new TextBox
            {
                Text = defaultFolder,
                Location = new Point(26, 132),
                Size = new Size(375, 26),
                BackColor = Color.FromArgb(38, 40, 46),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle
            };
            this.Controls.Add(txtPath);

            Button btnBrowse = new Button
            {
                Text = "Browse...",
                Location = new Point(410, 131),
                Size = new Size(82, 27),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 48, 55),
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btnBrowse.FlatAppearance.BorderColor = Color.FromArgb(60, 64, 72);
            btnBrowse.Click += (s, e) =>
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = txtPath.Text;
                    if (fbd.ShowDialog() == DialogResult.OK)
                    {
                        txtPath.Text = Path.Combine(fbd.SelectedPath, "MouseAndKeyCounter");
                    }
                }
            };
            this.Controls.Add(btnBrowse);

            // Options Group
            Label lblOptions = new Label
            {
                Text = "Installation Options:",
                Location = new Point(24, 180),
                AutoSize = true,
                ForeColor = Color.FromArgb(180, 184, 192)
            };
            this.Controls.Add(lblOptions);

            chkDesktopShortcut = new CheckBox
            {
                Text = "Create Desktop shortcut",
                Checked = true,
                Location = new Point(32, 206),
                AutoSize = true,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            this.Controls.Add(chkDesktopShortcut);

            chkStartMenuShortcut = new CheckBox
            {
                Text = "Create Start Menu shortcut",
                Checked = true,
                Location = new Point(32, 234),
                AutoSize = true,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            this.Controls.Add(chkStartMenuShortcut);

            chkStartWithWindows = new CheckBox
            {
                Text = "Start with Windows on startup (minimized to tray)",
                Checked = true,
                Location = new Point(32, 262),
                AutoSize = true,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            this.Controls.Add(chkStartWithWindows);

            chkLaunchNow = new CheckBox
            {
                Text = "Launch Mouse and Key Press Counter after installation",
                Checked = true,
                Location = new Point(32, 290),
                AutoSize = true,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            this.Controls.Add(chkLaunchNow);

            // Progress Bar
            progressBar = new ProgressBar
            {
                Location = new Point(26, 330),
                Size = new Size(466, 12),
                Style = ProgressBarStyle.Continuous,
                Value = 0,
                Visible = false
            };
            this.Controls.Add(progressBar);

            // Status Label
            lblStatus = new Label
            {
                Text = "Ready to install.",
                Location = new Point(26, 350),
                Size = new Size(466, 22),
                ForeColor = Color.FromArgb(157, 163, 174)
            };
            this.Controls.Add(lblStatus);

            // Bottom Buttons
            btnInstall = new Button
            {
                Text = "Install",
                Location = new Point(294, 385),
                Size = new Size(100, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(53, 202, 164),
                ForeColor = Color.FromArgb(20, 22, 25),
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnInstall.FlatAppearance.BorderSize = 0;
            btnInstall.Click += BtnInstall_Click;
            this.Controls.Add(btnInstall);

            btnCancel = new Button
            {
                Text = "Cancel",
                Location = new Point(404, 385),
                Size = new Size(88, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(42, 45, 52),
                ForeColor = Color.FromArgb(200, 200, 200),
                Cursor = Cursors.Hand
            };
            btnCancel.FlatAppearance.BorderColor = Color.FromArgb(60, 64, 72);
            btnCancel.Click += (s, e) => this.Close();
            this.Controls.Add(btnCancel);
        }

        private void BtnInstall_Click(object sender, EventArgs e)
        {
            if (isFinished)
            {
                this.Close();
                return;
            }

            try
            {
                btnInstall.Enabled = false;
                btnCancel.Enabled = false;
                progressBar.Visible = true;
                progressBar.Value = 15;
                lblStatus.Text = "Closing existing instances...";

                foreach (Process p in Process.GetProcessesByName("MouseAndKeyCounter"))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(2000);
                    }
                    catch { }
                }

                lblStatus.Text = "Preparing installation directory...";

                string installDir = txtPath.Text.Trim();
                if (!Directory.Exists(installDir))
                {
                    Directory.CreateDirectory(installDir);
                }
                string resDir = Path.Combine(installDir, "Resources");
                if (!Directory.Exists(resDir))
                {
                    Directory.CreateDirectory(resDir);
                }

                progressBar.Value = 35;
                lblStatus.Text = "Copying program files...";

                string exeTarget = Path.Combine(installDir, "MouseAndKeyCounter.exe");
                string icoTarget = Path.Combine(resDir, "app.ico");

                // Extract embedded or copy adjacent
                ExtractOrCopyFile("AppExecutable", "MouseAndKeyCounter.exe", exeTarget);
                ExtractOrCopyFile("AppIcon", "Resources\\app.ico", icoTarget);

                progressBar.Value = 65;
                lblStatus.Text = "Creating shortcuts...";

                // Create Desktop Shortcut
                if (chkDesktopShortcut.Checked)
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string lnk = Path.Combine(desktop, "Mouse and Key Press Counter.lnk");
                    CreateShortcut(lnk, exeTarget, installDir, icoTarget, "Mouse and Key Press Counter");
                }

                // Create Start Menu Shortcut
                if (chkStartMenuShortcut.Checked)
                {
                    string startMenu = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                        "Programs");
                    string lnk = Path.Combine(startMenu, "Mouse and Key Press Counter.lnk");
                    CreateShortcut(lnk, exeTarget, installDir, icoTarget, "Mouse and Key Press Counter");
                }

                progressBar.Value = 85;
                lblStatus.Text = "Configuring settings...";

                // Configure Start with Windows
                if (chkStartWithWindows.Checked)
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (key != null)
                        {
                            key.SetValue("MouseAndKeyCounter", string.Format("\"{0}\" --minimized", exeTarget));
                        }
                    }
                }

                // Create uninstaller batch script
                string uninstBat = Path.Combine(installDir, "Uninstall.bat");
                string batContent = string.Format(
                    "@echo off\r\n" +
                    "taskkill /f /im MouseAndKeyCounter.exe >nul 2>&1\r\n" +
                    "reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"MouseAndKeyCounter\" /f >nul 2>&1\r\n" +
                    "del /f /q \"{0}\\Mouse and Key Press Counter.lnk\" >nul 2>&1\r\n" +
                    "del /f /q \"{1}\\Mouse and Key Press Counter.lnk\" >nul 2>&1\r\n" +
                    "echo Uninstallation complete.\r\n" +
                    "pause\r\n",
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"));
                File.WriteAllText(uninstBat, batContent);

                progressBar.Value = 100;
                lblStatus.ForeColor = Color.FromArgb(53, 202, 164);
                lblStatus.Text = "Installation completed successfully!";

                if (chkLaunchNow.Checked)
                {
                    Process.Start(new ProcessStartInfo(exeTarget) { WorkingDirectory = installDir });
                }

                btnInstall.Text = "Finish";
                btnInstall.Enabled = true;
                btnCancel.Visible = false;
                isFinished = true;
            }
            catch (Exception ex)
            {
                lblStatus.ForeColor = Color.FromArgb(239, 68, 68);
                lblStatus.Text = "Error during installation: " + ex.Message;
                btnInstall.Enabled = true;
                btnCancel.Enabled = true;
            }
        }

        private void ExtractOrCopyFile(string resourceName, string relativeLocalPath, string destination)
        {
            // 1. Try manifest resource
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (stream != null)
                    {
                        using (FileStream fs = new FileStream(destination, FileMode.Create, FileAccess.Write))
                        {
                            stream.CopyTo(fs);
                        }
                        return;
                    }
                }
            }
            catch { }

            // 2. Try adjacent file
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string localCandidate = Path.Combine(baseDir, relativeLocalPath);
            if (!File.Exists(localCandidate))
            {
                // Also check ..\bin\Release\ or src\
                localCandidate = Path.Combine(baseDir, "..", "bin", "Release", relativeLocalPath);
                if (!File.Exists(localCandidate))
                {
                    localCandidate = Path.Combine(baseDir, "..", "src", relativeLocalPath);
                }
            }

            if (File.Exists(localCandidate))
            {
                File.Copy(localCandidate, destination, true);
            }
        }

        private void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    dynamic shell = Activator.CreateInstance(shellType);
                    dynamic shortcut = shell.CreateShortcut(shortcutPath);
                    shortcut.TargetPath = targetPath;
                    shortcut.WorkingDirectory = workingDir;
                    shortcut.IconLocation = iconPath;
                    shortcut.Description = description;
                    shortcut.Save();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("CreateShortcut error: " + ex.Message);
            }
        }

        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }
}

