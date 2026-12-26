using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace ScenarioOnDrive.Core.Storage
{
    public static class JsonFileStore
    {
        private static DataContractJsonSerializer CreateSerializer<T>()
        {
            var settings = new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true
            };
            return new DataContractJsonSerializer(typeof(T), settings);
        }

        public static string Serialize<T>(T value)
        {
            var serializer = CreateSerializer<T>();
            using (var ms = new MemoryStream())
            {
                serializer.WriteObject(ms, value);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return default(T);
            }
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var ms = new MemoryStream(bytes))
            {
                return DeserializeFromStream<T>(ms);
            }
        }

        public static T DeserializeFromStream<T>(Stream stream)
        {
            if (stream == null)
            {
                return default(T);
            }
            var serializer = CreateSerializer<T>();
            return (T)serializer.ReadObject(stream);
        }

        public static T LoadOrDefault<T>(string filePath, Func<T> defaultFactory)
        {
            if (!File.Exists(filePath))
            {
                return defaultFactory();
            }
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            T parsed = Deserialize<T>(json);
            return parsed != null ? parsed : defaultFactory();
        }

        public static void SaveAtomic<T>(string filePath, T value)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = Serialize(value);
            string tempPath = filePath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));

            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                File.Move(tempPath, filePath);
            }
            catch
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
                throw;
            }
        }
    }
}
