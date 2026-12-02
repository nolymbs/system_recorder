using System;
using System.IO;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public static class AdminAuthService
    {
        private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SystemRecorder";
        private const int Pbkdf2Iterations = 10000;

        public static void HashPassword(string password, out string saltB64, out string hashB64)
        {
            byte[] salt = new byte[16];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(salt);
            }
            saltB64 = Convert.ToBase64String(salt);

            using (Rfc2898DeriveBytes pbkdf2 = new Rfc2898DeriveBytes(password ?? "", salt, Pbkdf2Iterations))
            {
                byte[] hash = pbkdf2.GetBytes(32);
                hashB64 = Convert.ToBase64String(hash);
            }
        }

        public static bool VerifyPassword(string candidatePassword, string saltB64, string expectedHashB64)
        {
            if (string.IsNullOrEmpty(candidatePassword) ||
                string.IsNullOrEmpty(saltB64) ||
                string.IsNullOrEmpty(expectedHashB64))
            {
                return false;
            }

            try
            {
                byte[] salt = Convert.FromBase64String(saltB64);
                byte[] expected = Convert.FromBase64String(expectedHashB64);
                byte[] actual;
                using (Rfc2898DeriveBytes pbkdf2 = new Rfc2898DeriveBytes(candidatePassword, salt, Pbkdf2Iterations))
                {
                    actual = pbkdf2.GetBytes(expected.Length);
                }

                if (actual.Length != expected.Length) return false;
                int diff = 0;
                for (int i = 0; i < expected.Length; i++)
                {
                    diff |= (actual[i] ^ expected[i]);
                }
                return diff == 0;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsCustomServerLockEnabled(StatsData stats, out string saltB64, out string hashB64)
        {
            saltB64 = null;
            hashB64 = null;

            // 1. Check live StatsData in memory
            if (stats != null && stats.SyncConfig != null &&
                !string.IsNullOrWhiteSpace(stats.SyncConfig.CustomServerUrl) &&
                !string.IsNullOrEmpty(stats.SyncConfig.AdminPasswordSalt) &&
                !string.IsNullOrEmpty(stats.SyncConfig.AdminPasswordHash))
            {
                saltB64 = stats.SyncConfig.AdminPasswordSalt;
                hashB64 = stats.SyncConfig.AdminPasswordHash;
                return true;
            }

            // 2. Check HKLM & HKCU Uninstall Registry (survives across UAC elevation user switches)
            if (TryReadLockFromRegistry(Registry.LocalMachine, out saltB64, out hashB64) ||
                TryReadLockFromRegistry(Registry.CurrentUser, out saltB64, out hashB64))
            {
                return true;
            }

            // 3. Check install_profile.json next to executable
            try
            {
                string seedPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "install_profile.json");
                if (File.Exists(seedPath))
                {
                    var js = new JavaScriptSerializer();
                    var seed = js.Deserialize<InstallSeedConfig>(File.ReadAllText(seedPath));
                    if (seed != null && seed.SyncConfig != null &&
                        !string.IsNullOrWhiteSpace(seed.SyncConfig.CustomServerUrl) &&
                        !string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordSalt) &&
                        !string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordHash))
                    {
                        saltB64 = seed.SyncConfig.AdminPasswordSalt;
                        hashB64 = seed.SyncConfig.AdminPasswordHash;
                        return true;
                    }
                }
            }
            catch { }

            // 4. Fallback: load user stats.json if stats was not passed
            if (stats == null)
            {
                try
                {
                    var storage = new StorageService();
                    var loaded = storage.Load();
                    if (loaded != null && loaded.SyncConfig != null &&
                        !string.IsNullOrWhiteSpace(loaded.SyncConfig.CustomServerUrl) &&
                        !string.IsNullOrEmpty(loaded.SyncConfig.AdminPasswordSalt) &&
                        !string.IsNullOrEmpty(loaded.SyncConfig.AdminPasswordHash))
                    {
                        saltB64 = loaded.SyncConfig.AdminPasswordSalt;
                        hashB64 = loaded.SyncConfig.AdminPasswordHash;
                        return true;
                    }
                }
                catch { }
            }

            return false;
        }

        private static bool TryReadLockFromRegistry(RegistryKey root, out string saltB64, out string hashB64)
        {
            saltB64 = null;
            hashB64 = null;
            try
            {
                using (RegistryKey key = root.OpenSubKey(UninstallRegPath, false))
                {
                    if (key == null) return false;
                    object customObj = key.GetValue("CustomServerLock");
                    object saltObj = key.GetValue("AdminLockSalt");
                    object hashObj = key.GetValue("AdminLockHash");
                    bool hasCustom = (customObj is int && (int)customObj == 1) ||
                                     (customObj != null && customObj.ToString() == "1");
                    string s = saltObj != null ? saltObj.ToString() : null;
                    string h = hashObj != null ? hashObj.ToString() : null;
                    if (hasCustom && !string.IsNullOrEmpty(s) && !string.IsNullOrEmpty(h))
                    {
                        saltB64 = s;
                        hashB64 = h;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// If custom server lock is active, prompts for and verifies the initial Admin Password.
        /// If no custom server lock is set, immediately returns true without prompting.
        /// </summary>
        public static bool PromptAndVerifyAdminPassword(string title, string description, StatsData stats, Window owner = null)
        {
            string saltB64, hashB64;
            if (!IsCustomServerLockEnabled(stats, out saltB64, out hashB64))
            {
                return true;
            }

            return ShowPasswordPromptWindow(title, description, saltB64, hashB64, owner);
        }

        private static bool ShowPasswordPromptWindow(string title, string description, string saltB64, string hashB64, Window owner)
        {
            bool authorized = false;

            Window dlg = new Window();
            dlg.Title = string.IsNullOrEmpty(title) ? "Administrator Password Required" : title;
            dlg.Width = 400;
            dlg.SizeToContent = SizeToContent.Height;
            dlg.WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
            if (owner != null && owner.IsLoaded) dlg.Owner = owner;
            dlg.ResizeMode = ResizeMode.NoResize;
            dlg.Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#18191c");
            dlg.Foreground = Brushes.White;
            dlg.Topmost = true;
            dlg.ShowInTaskbar = false;

            try
            {
                var ico = AppIconHelper.GetAppImageSource();
                if (ico != null) dlg.Icon = ico;
            }
            catch { }

            Border outer = new Border
            {
                BorderBrush = (SolidColorBrush)new BrushConverter().ConvertFromString("#2e3238"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20)
            };

            StackPanel root = new StackPanel();

            TextBlock lblTitle = new TextBlock
            {
                Text = dlg.Title,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 0, 0, 6)
            };
            root.Children.Add(lblTitle);

            TextBlock lblDesc = new TextBlock
            {
                Text = string.IsNullOrEmpty(description)
                    ? "This workstation uses a locked custom server policy. Enter the admin password set during installation:"
                    : description,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#9da3ae"),
                Margin = new Thickness(0, 0, 0, 12)
            };
            root.Children.Add(lblDesc);

            PasswordBox pwdBox = new PasswordBox
            {
                Height = 32,
                Padding = new Thickness(8, 5, 8, 5),
                FontSize = 13,
                Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#141518"),
                Foreground = Brushes.White,
                BorderBrush = (SolidColorBrush)new BrushConverter().ConvertFromString("#2e3238"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 8)
            };
            root.Children.Add(pwdBox);

            TextBlock lblErr = new TextBlock
            {
                Text = "",
                FontSize = 11.5,
                Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#f87171"),
                Margin = new Thickness(0, 0, 0, 10),
                Visibility = Visibility.Collapsed
            };
            root.Children.Add(lblErr);

            Grid btnRow = new Grid();
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Button btnCancel = new Button
            {
                Content = "Cancel",
                Height = 32,
                Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#2a2d34"),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                IsCancel = true
            };
            Grid.SetColumn(btnCancel, 0);
            btnCancel.Click += delegate { dlg.DialogResult = false; };
            btnRow.Children.Add(btnCancel);

            Button btnOk = new Button
            {
                Content = "Unlock",
                Height = 32,
                FontWeight = FontWeights.Bold,
                Background = (SolidColorBrush)new BrushConverter().ConvertFromString("#35caa4"),
                Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#141619"),
                BorderThickness = new Thickness(0),
                IsDefault = true
            };
            Grid.SetColumn(btnOk, 2);
            btnOk.Click += delegate
            {
                if (VerifyPassword(pwdBox.Password, saltB64, hashB64))
                {
                    authorized = true;
                    dlg.DialogResult = true;
                }
                else
                {
                    lblErr.Text = "Incorrect admin password. Please try again.";
                    lblErr.Visibility = Visibility.Visible;
                    pwdBox.Password = "";
                    pwdBox.Focus();
                }
            };
            btnRow.Children.Add(btnOk);

            root.Children.Add(btnRow);
            outer.Child = root;
            dlg.Content = outer;
            dlg.Loaded += delegate { pwdBox.Focus(); };

            bool? res = dlg.ShowDialog();
            return res == true && authorized;
        }
    }
}
