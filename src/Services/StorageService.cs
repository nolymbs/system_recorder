using System;
using System.IO;
using System.Web.Script.Serialization;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public class StorageService
    {
        private readonly string _storageFilePath;
        private readonly string _dataDirectory;
        private readonly JavaScriptSerializer _serializer;
        private readonly object _lock = new object();

        public string DataDirectory { get { return _dataDirectory; } }
        public string StorageFilePath { get { return _storageFilePath; } }

        public StorageService()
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
            if (!Directory.Exists(_dataDirectory))
            {
                Directory.CreateDirectory(_dataDirectory);
            }
            _storageFilePath = Path.Combine(_dataDirectory, "stats.json");
            _serializer = new JavaScriptSerializer();

            // Seamless migration: If stats.json doesn't exist yet in My Documents, copy from legacy AppData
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

        public StatsData Load()
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(_storageFilePath))
                    {
                        string json = File.ReadAllText(_storageFilePath);
                        var data = _serializer.Deserialize<StatsData>(json);
                        if (data != null)
                        {
                            if (data.DailyHistory == null)
                                data.DailyHistory = new System.Collections.Generic.Dictionary<string, DayStat>();
                            if (data.FirstRecordedDate == default(DateTime))
                                data.FirstRecordedDate = DateTime.Now;
                            return data;
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.Load error: " + ex.Message);
                }

                // Default new state
                var fresh = new StatsData();
                fresh.FirstRecordedDate = DateTime.Now;
                return fresh;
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
                    System.Diagnostics.Debug.WriteLine("StorageService.Save error: " + ex.Message);
                }
            }
        }

        public bool ExportBackup(StatsData data, string destinationFilePath)
        {
            if (data == null || string.IsNullOrEmpty(destinationFilePath)) return false;
            lock (_lock)
            {
                try
                {
                    string json = _serializer.Serialize(data);
                    File.WriteAllText(destinationFilePath, json);
                    return true;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("StorageService.ExportBackup error: " + ex.Message);
                    return false;
                }
            }
        }

        public StatsData ImportBackup(string sourceFilePath)
        {
            if (string.IsNullOrEmpty(sourceFilePath) || !File.Exists(sourceFilePath)) return null;
            lock (_lock)
            {
                try
                {
                    string json = File.ReadAllText(sourceFilePath);
                    var data = _serializer.Deserialize<StatsData>(json);
                    if (data != null)
                    {
                        if (data.DailyHistory == null)
                            data.DailyHistory = new System.Collections.Generic.Dictionary<string, DayStat>();
                        if (data.FirstRecordedDate == default(DateTime))
                            data.FirstRecordedDate = DateTime.Now;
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
