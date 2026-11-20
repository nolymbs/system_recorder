using System;
using System.IO;
using System.Web.Script.Serialization;
using MouseAndKeyCounter.Models;

namespace MouseAndKeyCounter.Services
{
    public class StorageService
    {
        private readonly string _storageFilePath;
        private readonly JavaScriptSerializer _serializer;
        private readonly object _lock = new object();

        public StorageService()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "MouseAndKeyCounter");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            _storageFilePath = Path.Combine(dir, "stats.json");
            _serializer = new JavaScriptSerializer();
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
    }
}

