using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public class InstallSeedConfig
    {
        public UserProfileConfig UserProfile { get; set; }
        public ServerSyncConfig SyncConfig { get; set; }
    }

    public class StorageService
    {
        private readonly string _storageFilePath;
        private readonly string _dataDirectory;
        private readonly JavaScriptSerializer _serializer;
        private readonly object _lock = new object();

        // Encryption keys derived deterministically for authenticated Base64 backup archives
        private static readonly byte[] MagicHeader = new byte[] { (byte)'S', (byte)'R', (byte)'E', (byte)'1' };
        private static readonly byte[] AesKey = ComputeSha256("SystemRecorder::Nolymbs::BackupAesKey::v1");
        private static readonly byte[] HmacKey = ComputeSha256("SystemRecorder::Nolymbs::BackupHmacKey::v1");

        public string DataDirectory { get { return _dataDirectory; } }
        public string StorageFilePath { get { return _storageFilePath; } }

        private static byte[] ComputeSha256(string secret)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(Encoding.UTF8.GetBytes(secret));
            }
        }

        public StorageService() : this(null)
        {
        }

        public StorageService(string customDataDirectory)
        {
            if (!string.IsNullOrEmpty(customDataDirectory))
            {
                _dataDirectory = customDataDirectory;
            }
            else
            {
                // Primary storage in My Documents\System Recorder
                string myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrEmpty(myDocs))
                {
                    myDocs = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(myDocs))
                        myDocs = Path.Combine(myDocs, "Documents");
                    else
                        myDocs = AppDomain.CurrentDomain.BaseDirectory;
                }
                _dataDirectory = Path.Combine(myDocs, "System Recorder");
            }
            try
            {
                if (!Directory.Exists(_dataDirectory))
                {
                    Directory.CreateDirectory(_dataDirectory);
                }
            }
            catch
            {
                try
                {
                    string fallback = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "System Recorder");
                    if (!Directory.Exists(fallback)) Directory.CreateDirectory(fallback);
                    _dataDirectory = fallback;
                }
                catch
                {
                    _dataDirectory = AppDomain.CurrentDomain.BaseDirectory;
                }
            }
            _storageFilePath = Path.Combine(_dataDirectory, "stats.json");
            _serializer = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };

            // Seamless migration: If stats.json doesn't exist yet in My Documents, copy from legacy AppData
            if (string.IsNullOrEmpty(customDataDirectory))
            {
                try
                {
                    if (!File.Exists(_storageFilePath))
                    {
                        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                        string legacy1 = Path.Combine(appData, "MouseAndKeyCounter", "stats.json");
                        string legacy2 = Path.Combine(appData, "SystemRecorder", "stats.json");

                        if (File.Exists(legacy1))
                        {
                            File.Copy(legacy1, _storageFilePath, true);
                        }
                        else if (File.Exists(legacy2))
                        {
                            File.Copy(legacy2, _storageFilePath, true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService migration error: " + ex.Message);
                }
            }
        }

        public StatsData Load()
        {
            lock (_lock)
            {
                StatsData data = null;
                try
                {
                    if (File.Exists(_storageFilePath))
                    {
                        string json = File.ReadAllText(_storageFilePath);
                        data = _serializer.Deserialize<StatsData>(json);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.Load error: " + ex.Message);
                }

                if (data == null)
                {
                    data = new StatsData();
                    data.FirstRecordedDate = DateTime.Now;
                }

                EnsureDataIntegrity(data);
                MergeInstallSeedIfNeeded(data);
                return data;
            }
        }

        private static void EnsureDataIntegrity(StatsData data)
        {
            if (data.DailyHistory == null)
                data.DailyHistory = new System.Collections.Generic.Dictionary<string, DayStat>();
            if (data.AllTimeAppDurations == null)
                data.AllTimeAppDurations = new System.Collections.Generic.Dictionary<string, long>();
            if (data.AllTimeAppDownloads == null)
                data.AllTimeAppDownloads = new System.Collections.Generic.Dictionary<string, long>();
            if (data.AllTimeAppUploads == null)
                data.AllTimeAppUploads = new System.Collections.Generic.Dictionary<string, long>();
            if (data.Overlay == null)
                data.Overlay = new OverlayConfig();
            if (data.UserProfile == null)
                data.UserProfile = new UserProfileConfig();
            data.UserProfile.EnsureDefaults();
            if (data.SyncConfig == null)
                data.SyncConfig = new ServerSyncConfig();
            if (string.IsNullOrEmpty(data.SyncConfig.TransitEncryptionPassword))
                data.SyncConfig.TransitEncryptionPassword = ServerSyncConfig.DefaultTransitPassword;
            if (data.SyncConfig.ScreenshotIntervalMinutes <= 0)
                data.SyncConfig.ScreenshotIntervalMinutes = 5;
            if (data.SyncConfig.ScreenshotQuality <= 0)
                data.SyncConfig.ScreenshotQuality = 30;
            if (data.FirstRecordedDate == default(DateTime))
                data.FirstRecordedDate = DateTime.Now;

            data.ReconcileTotalUptime();
        }

        private void MergeInstallSeedIfNeeded(StatsData data)
        {
            try
            {
                string seedPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "install_profile.json");
                if (!File.Exists(seedPath)) return;

                string seedJson = File.ReadAllText(seedPath, Encoding.UTF8);
                var seed = _serializer.Deserialize<InstallSeedConfig>(seedJson);
                if (seed == null) return;

                bool changed = false;
                if (seed.UserProfile != null)
                {
                    if (string.IsNullOrEmpty(data.UserProfile.Username) && !string.IsNullOrEmpty(seed.UserProfile.Username))
                    {
                        data.UserProfile.Username = seed.UserProfile.Username;
                        data.UserProfile.FirstName = seed.UserProfile.FirstName;
                        data.UserProfile.LastName = seed.UserProfile.LastName;
                        data.UserProfile.AcceptedTnc = seed.UserProfile.AcceptedTnc;
                        if (!string.IsNullOrEmpty(seed.UserProfile.DeviceId))
                            data.UserProfile.DeviceId = seed.UserProfile.DeviceId;
                        if (!string.IsNullOrEmpty(seed.UserProfile.InstallDateUtc))
                            data.UserProfile.InstallDateUtc = seed.UserProfile.InstallDateUtc;
                        changed = true;
                    }
                    // Always prefer actual current Windows desktop username if missing
                    if (string.IsNullOrEmpty(data.UserProfile.WindowsUsername))
                    {
                        data.UserProfile.WindowsUsername = Environment.UserName ?? seed.UserProfile.WindowsUsername;
                        changed = true;
                    }
                }

                if (seed.SyncConfig != null)
                {
                    if (!string.IsNullOrEmpty(seed.SyncConfig.CustomServerUrl) &&
                        (string.IsNullOrEmpty(data.SyncConfig.CustomServerUrl) || string.IsNullOrEmpty(data.SyncConfig.AdminPasswordHash)))
                    {
                        data.SyncConfig.SyncEnabled = true;
                        data.SyncConfig.CustomServerUrl = seed.SyncConfig.CustomServerUrl;
                        if (!string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordSalt))
                            data.SyncConfig.AdminPasswordSalt = seed.SyncConfig.AdminPasswordSalt;
                        if (!string.IsNullOrEmpty(seed.SyncConfig.AdminPasswordHash))
                            data.SyncConfig.AdminPasswordHash = seed.SyncConfig.AdminPasswordHash;
                        changed = true;
                    }
                }

                if (changed)
                {
                    Save(data);
                }
            }
            catch { }
        }

        public static string EncodeSeedToBase64(InstallSeedConfig seed)
        {
            var js = new JavaScriptSerializer();
            string json = js.Serialize(seed);
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }

        public static InstallSeedConfig DecodeSeedFromBase64(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(b64);
                string json = Encoding.UTF8.GetString(bytes);
                var js = new JavaScriptSerializer();
                return js.Deserialize<InstallSeedConfig>(json);
            }
            catch
            {
                return null;
            }
        }

        public string SerializeData(StatsData data)
        {
            if (data == null) return null;
            lock (_lock)
            {
                return _serializer.Serialize(data);
            }
        }

        public void WriteJsonSnapshot(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            lock (_lock)
            {
                try
                {
                    string tempPath = _storageFilePath + ".tmp";
                    File.WriteAllText(tempPath, json);
                    if (File.Exists(_storageFilePath))
                    {
                        File.Delete(_storageFilePath);
                    }
                    File.Move(tempPath, _storageFilePath);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.WriteJsonSnapshot error: " + ex.Message);
                }
            }
        }

        public void Save(StatsData data)
        {
            if (data == null) return;

            lock (_lock)
            {
                try
                {
                    string json = _serializer.Serialize(data);
                    WriteJsonSnapshot(json);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.Save error: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Encrypts StatsData using AES-256-CBC + HMAC-SHA256 and encodes as Base64
        /// so exported files cannot be viewed or edited in plain text.
        /// </summary>
        public bool ExportBackup(StatsData data, string destinationFilePath)
        {
            if (data == null || string.IsNullOrEmpty(destinationFilePath)) return false;
            lock (_lock)
            {
                try
                {
                    string json = _serializer.Serialize(data);
                    byte[] plainBytes = Encoding.UTF8.GetBytes(json);

                    byte[] iv;
                    byte[] cipherBytes;
                    using (var aes = new AesCryptoServiceProvider())
                    {
                        aes.KeySize = 256;
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = AesKey;
                        aes.GenerateIV();
                        iv = aes.IV;

                        using (var ms = new MemoryStream())
                        using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                        {
                            cs.Write(plainBytes, 0, plainBytes.Length);
                            cs.FlushFinalBlock();
                            cipherBytes = ms.ToArray();
                        }
                    }

                    // Format: [4-byte Magic "SRE1"][16-byte IV][cipherBytes] + [32-byte HMAC-SHA256]
                    byte[] authPayload = new byte[MagicHeader.Length + iv.Length + cipherBytes.Length];
                    Buffer.BlockCopy(MagicHeader, 0, authPayload, 0, MagicHeader.Length);
                    Buffer.BlockCopy(iv, 0, authPayload, MagicHeader.Length, iv.Length);
                    Buffer.BlockCopy(cipherBytes, 0, authPayload, MagicHeader.Length + iv.Length, cipherBytes.Length);

                    byte[] tag;
                    using (var hmac = new HMACSHA256(HmacKey))
                    {
                        tag = hmac.ComputeHash(authPayload);
                    }

                    byte[] finalPacket = new byte[authPayload.Length + tag.Length];
                    Buffer.BlockCopy(authPayload, 0, finalPacket, 0, authPayload.Length);
                    Buffer.BlockCopy(tag, 0, finalPacket, authPayload.Length, tag.Length);

                    string base64Out = Convert.ToBase64String(finalPacket, Base64FormattingOptions.InsertLineBreaks);
                    File.WriteAllText(destinationFilePath, base64Out, Encoding.UTF8);
                    return true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.ExportBackup error: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// Validates Base64 ciphertext integrity and decrypts the backup archive back into StatsData.
        /// Plain-text files or modified ciphertext are rejected.
        /// </summary>
        public StatsData ImportBackup(string sourceFilePath)
        {
            if (string.IsNullOrEmpty(sourceFilePath) || !File.Exists(sourceFilePath)) return null;
            lock (_lock)
            {
                try
                {
                    string rawText = File.ReadAllText(sourceFilePath, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(rawText)) return null;

                    byte[] packet = Convert.FromBase64String(rawText.Trim());
                    int minLen = MagicHeader.Length + 16 + 16 + 32; // Magic + IV + min 1 AES block + 32-byte HMAC
                    if (packet.Length < minLen) return null;

                    // Verify magic header
                    for (int i = 0; i < MagicHeader.Length; i++)
                    {
                        if (packet[i] != MagicHeader[i]) return null;
                    }

                    int authLen = packet.Length - 32;
                    byte[] authPayload = new byte[authLen];
                    byte[] storedTag = new byte[32];
                    Buffer.BlockCopy(packet, 0, authPayload, 0, authLen);
                    Buffer.BlockCopy(packet, authLen, storedTag, 0, 32);

                    byte[] computedTag;
                    using (var hmac = new HMACSHA256(HmacKey))
                    {
                        computedTag = hmac.ComputeHash(authPayload);
                    }

                    int diff = 0;
                    for (int i = 0; i < 32; i++) diff |= storedTag[i] ^ computedTag[i];
                    if (diff != 0) return null;

                    byte[] iv = new byte[16];
                    Buffer.BlockCopy(authPayload, MagicHeader.Length, iv, 0, 16);
                    int cipherOffset = MagicHeader.Length + 16;
                    int cipherLen = authLen - cipherOffset;
                    if (cipherLen <= 0) return null;

                    byte[] plainBytes;
                    using (var aes = new AesCryptoServiceProvider())
                    {
                        aes.KeySize = 256;
                        aes.Mode = CipherMode.CBC;
                        aes.Padding = PaddingMode.PKCS7;
                        aes.Key = AesKey;
                        aes.IV = iv;

                        using (var ms = new MemoryStream())
                        using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                        {
                            cs.Write(authPayload, cipherOffset, cipherLen);
                            cs.FlushFinalBlock();
                            plainBytes = ms.ToArray();
                        }
                    }

                    string json = Encoding.UTF8.GetString(plainBytes);
                    var data = _serializer.Deserialize<StatsData>(json);
                    if (data != null)
                    {
                        EnsureDataIntegrity(data);
                        return data;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.ImportBackup error: " + ex.Message);
                }
                return null;
            }
        }
    }
}
