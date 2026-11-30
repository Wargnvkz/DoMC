#pragma warning disable IDE0063
#pragma warning disable IDE0090
#pragma warning disable IDE0290
using DoMCLib.Classes.Configuration;
using DoMCLib.Exceptions;
using DoMCLib.Tools;
using Microsoft.AspNetCore.Components.Forms;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DoMCLib.Configuration
{
    /// <summary>
    /// Данные конфигурации
    /// </summary>
    public class ApplicationConfiguration
    {
        private static string HardwareSettingsFile = "HardwareSettings.json";
        private static string ReadingSocketsSettingsFile = "ReadingSocketsSettings.json";
        private static string ProcessingDataSettingsFile = "ProcessingDataSettings.json";
        private static string MetaDataFile = "metadata.json";
        public HardwareSettings HardwareSettings { get; set; } = new HardwareSettings();
        public ReadingSocketsSettings ReadingSocketsSettings { get; set; } = new ReadingSocketsSettings(96);
        public ProcessingDataSettings ProcessingDataSettings { get; set; } = new ProcessingDataSettings(96);

        private readonly string ConfigurationFilePath;
        private const int CurrentFileVersion = 2;

        public ApplicationConfiguration(string configurationFilePath)
        {
            // Инициализация с значениями по умолчанию или загрузка из файла
            ConfigurationFilePath = configurationFilePath;

        }

        public bool LoadZIPConfiguration(string filename = null)
        {
            if (String.IsNullOrEmpty(filename)) filename = ConfigurationFilePath;
            if (File.Exists(filename))
            {
                try
                {
                    using (ZipArchive archive = ZipFile.OpenRead(filename))
                    {
                        var metadata = ApplicationConfiguration.ReadZipEntry<dynamic>(archive, MetaDataFile);
                        int fileVersion = metadata?.FileVersion != null ? int.Parse((string)metadata.FileVersion) : 1;

                        if (fileVersion != CurrentFileVersion)
                        {
                            MigrateData(fileVersion, CurrentFileVersion);
                        }

                        HardwareSettings = ReadZipEntry<HardwareSettings>(archive, HardwareSettingsFile) ?? new HardwareSettings();
                        ReadingSocketsSettings = ReadZipEntry<ReadingSocketsSettings>(archive, ReadingSocketsSettingsFile) ?? new ReadingSocketsSettings(96);
                        ProcessingDataSettings = ReadZipEntry<ProcessingDataSettings>(archive, ProcessingDataSettingsFile) ?? new ProcessingDataSettings(96);
                        SaveFileAllConfiguration();
                        return true;
                    }
                }
                catch (FileNotFoundException ex)
                {
                    HardwareSettings = new HardwareSettings();
                    ReadingSocketsSettings = new ReadingSocketsSettings(96);
                    ProcessingDataSettings = new ProcessingDataSettings(96);
                    SaveZIPAllConfiguration(filename);
                    return false;
                }
            }
            return false;
        }
        public void LoadFileConfiguration()
        {
            try
            {
                HardwareSettings = ReadFile<HardwareSettings>(HardwareSettingsFile) ?? new HardwareSettings();

            }
            catch (FileNotFoundException ex)
            {
                HardwareSettings = new HardwareSettings();
                SaveFileAllConfiguration();
            }
            catch (Exception ex)
            {
                throw new Exception($"Ошибка при чтении файла {HardwareSettingsFile}", ex);
            }

            try
            {
                ReadingSocketsSettings = ReadFile<ReadingSocketsSettings>(ReadingSocketsSettingsFile) ?? new ReadingSocketsSettings(96);

            }
            catch (FileNotFoundException ex)
            {
                ReadingSocketsSettings = new ReadingSocketsSettings(96);
                SaveFileAllConfiguration();
            }
            catch (Exception ex)
            {
                throw new Exception($"Ошибка при чтении файла {ReadingSocketsSettingsFile}", ex);
            }


            try
            {
                ProcessingDataSettings = ReadFile<ProcessingDataSettings>(ProcessingDataSettingsFile) ?? new ProcessingDataSettings(96);

            }
            catch (FileNotFoundException ex)
            {
                ProcessingDataSettings = new ProcessingDataSettings(96);
                SaveFileAllConfiguration();
            }
            catch (Exception ex)
            {
                throw new Exception($"Ошибка при чтении файла {ProcessingDataSettingsFile}", ex);
            }

        }

        private void MigrateData(int oldVersion, int newVersion)
        {
            if (oldVersion < 2)
            {/*
                if (Configuration.ReadingSocketsSettings.NewField == null)
                {
                    Configuration.ReadingSocketsSettings.NewField = "DefaultValue";
                }*/
            }

        }

        private void UpdateZipEntry<T>(string filename, string entryName, T data)
        {
            using (MemoryStream memoryStream = new MemoryStream())
            {
                var json = JsonConvert.SerializeObject(data);
                using (StreamWriter writer = new StreamWriter(memoryStream))
                {
                    writer.Write(json);
                    writer.Flush();
                    memoryStream.Position = 0;


                    using (FileStream zipToOpen = new FileStream(filename, FileMode.OpenOrCreate))
                    {
                        using (ZipArchive archive = new ZipArchive(zipToOpen, ZipArchiveMode.Update))
                        {
                            var entry = archive.GetEntry(entryName);
                            entry?.Delete();
                            entry = archive.CreateEntry(entryName);
                            using (Stream entryStream = entry.Open())
                            {
                                memoryStream.CopyTo(entryStream);
                            }
                        }
                    }
                }
            }
        }

        private static T? ReadZipEntry<T>(ZipArchive archive, string entryName)
        {
            var entry = archive.GetEntry(entryName);
            if (entry != null)
            {
                using (StreamReader reader = new StreamReader(entry.Open()))
                {
                    var json = reader.ReadToEnd();
                    return JsonConvert.DeserializeObject<T>(json, new JsonSerializerSettings
                    {
                        MissingMemberHandling = MissingMemberHandling.Ignore,
                        NullValueHandling = NullValueHandling.Include
                    });
                }
            }
            return default;
        }

        public void SaveZIPReadingSocketsSettings(string filename = null)
        {
            if (String.IsNullOrEmpty(filename)) filename = ConfigurationFilePath;

            UpdateZipEntry(filename, ReadingSocketsSettingsFile, ReadingSocketsSettings);
        }

        public void SaveZIPProcessingDataSettings(string filename = null)
        {
            if (String.IsNullOrEmpty(filename)) filename = ConfigurationFilePath;

            UpdateZipEntry(filename, ProcessingDataSettingsFile, ProcessingDataSettings);
        }
        public void SaveZIPHardwareSettings(string filename = null)
        {
            if (String.IsNullOrEmpty(filename)) filename = ConfigurationFilePath;

            UpdateZipEntry(filename, HardwareSettingsFile, HardwareSettings);
        }

        public void SaveZIPAllConfiguration(string filename = null)
        {
            if (String.IsNullOrEmpty(filename)) filename = ConfigurationFilePath;

            SaveZIPHardwareSettings(filename);
            SaveZIPReadingSocketsSettings(filename);
            SaveZIPProcessingDataSettings(filename);
            UpdateZipEntry(filename, "metadata.json", new { FileVersion = CurrentFileVersion.ToString(), LastUpdate = DateTime.UtcNow });
        }

        public void SaveZIPStandardSettings(string filename)
        {
            SaveZIPReadingSocketsSettings(filename);
            SaveZIPProcessingDataSettings(filename);
        }


        /// <summary>
        /// Обновление файла конфигурации с сериализацией данных в JSON. С защитой от внезапного выключения питания. Сначала создается временный файл, затем он переименовывается в основной файл.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="filename"></param>
        /// <param name="data"></param>
        public static void UpdateFile<T>(string filename, T data)
        {
            //создаем временный файл
            string tempFile = filename + ".tmp";
            var json = JsonConvert.SerializeObject(data);
            using (StreamWriter writer = new StreamWriter(tempFile))
            {
                writer.Write(json);
            }
            // если старый файл есть, то заменяем старый файл на новый, или, если нет, переименовываем временный файл в основной
            if (File.Exists(filename))
            {
                File.Replace(tempFile, filename, null);
            }
            else
            {
                File.Move(tempFile, filename);
            }
        }

        public static T? ReadFile<T>(string filename)
        {
            if (File.Exists(filename))
            {
                using (StreamReader reader = new StreamReader(filename))
                {
                    var json = reader.ReadToEnd();
                    return JsonConvert.DeserializeObject<T>(json, new JsonSerializerSettings
                    {
                        MissingMemberHandling = MissingMemberHandling.Ignore,
                        NullValueHandling = NullValueHandling.Include
                    });
                }
            }
            return default;
        }

        public void SaveFileReadingSocketsSettings()
        {
            UpdateFile(ReadingSocketsSettingsFile, ReadingSocketsSettings);
        }

        public void SaveFileProcessingDataSettings()
        {
            UpdateFile(ProcessingDataSettingsFile, ProcessingDataSettings);
        }
        public void SaveFileHardwareSettings()
        {
            UpdateFile(HardwareSettingsFile, HardwareSettings);
        }

        public void SaveFileAllConfiguration()
        {
            SaveFileHardwareSettings();
            SaveFileReadingSocketsSettings();
            SaveFileProcessingDataSettings();
        }

        public void LoadZIPStandardSettings(string filename)
        {
            if (File.Exists(filename))
            {
                try
                {
                    using (ZipArchive archive = ZipFile.OpenRead(filename))
                    {
                        ReadingSocketsSettings = ReadZipEntry<ReadingSocketsSettings>(archive, ReadingSocketsSettingsFile) ?? new ReadingSocketsSettings(96);
                        ProcessingDataSettings = ReadZipEntry<ProcessingDataSettings>(archive, ProcessingDataSettingsFile) ?? new ProcessingDataSettings(96);
                    }
                }
                catch (FileNotFoundException ex)
                {
                    ReadingSocketsSettings = new ReadingSocketsSettings(96);
                    ProcessingDataSettings = new ProcessingDataSettings(96);
                    SaveFileAllConfiguration();
                }
            }
        }

        public void SetCheckCard(int CardNumber, bool IsCardChecking)
        {
            for (var socket = 0; socket < 8; socket++)
            {
                var tcpcardsocket = new TCPCardSocket(CardNumber, socket);
                HardwareSettings.SocketsToCheck[HardwareSettings.CardSocket2EquipmentSocket[tcpcardsocket.InnerSocketNumber] - 1] = IsCardChecking;
            }
        }

        /*private void WriteCurrentConfigEntry<TContext>(string filename, TContext data)
        {
            var json = JsonConvert.SerializeObject(data);

            using(var sw=new StreamWriter(filename))
            {
                sw.Write(json);
            }
        }
        private TContext ReadCurrentConfigEntry<TContext>(string filename)
        {
            string json;
            using (var sr = new StreamReader(filename))
            {
                json = sr.ReadToEnd();
            }

            return JsonConvert.DeserializeObject<TContext>(json, new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Ignore,
                NullValueHandling = NullValueHandling.Include
            });
        }

        public void WriteCurrentConfig()
        {
            WriteCurrentConfigEntry(HardwareSettingsFile,HardwareSettings);
            WriteCurrentConfigEntry(ReadingSocketsSettingsFile, ReadingSocketsSettings);
            WriteCurrentConfigEntry(ProcessingDataSettingsFile,ProcessingDataSettings);
        }

        public void LoadCurrentConfig()
        {

            try
            {
                HardwareSettings=ReadCurrentConfigEntry<HardwareSettings>(HardwareSettingsFile);
                ReadingSocketsSettings= ReadCurrentConfigEntry<ReadingSocketsSettings>(ReadingSocketsSettingsFile);
                ProcessingDataSettings= ReadCurrentConfigEntry<ProcessingDataSettings>(ProcessingDataSettingsFile);
                
            }
            catch (FileNotFoundException ex)
            {
                HardwareSettings = new HardwareSettings();
                ReadingSocketsSettings = new ReadingSocketsSettings(96);
                ProcessingDataSettings = new ProcessingDataSettings(96);
                WriteCurrentConfig();
            }
        }
        public void SaveCurrentStandard() 
        {
            WriteCurrentConfigEntry(ProcessingDataSettingsFile, ProcessingDataSettings);
        }*/

        public ConfigurationFillStatus GetConfigurationFillStatus()
        {
            var configStatus = new ConfigurationFillStatus()
            {
                IsStandardRecalculationSettingsSet = HardwareSettings.IsStandardRecalculationSettingsSet(),
                IsRemoveDefectedPreformBlockConfigSet = HardwareSettings.IsRemoveDefectedPreformBlockConfigSet(),
                IsDBSettingsSet = HardwareSettings.IsDBSettingsSet(),
                IsLCBParametersSet = ReadingSocketsSettings.IsLCBSettingsSet(),
            };
            configStatus.SocketParametersStatus = new SocketParametersStatus[HardwareSettings.SocketQuantity];
            for (int socket = 0; socket < HardwareSettings.SocketQuantity; socket++)
            {
                configStatus.SocketParametersStatus[socket] = new SocketParametersStatus()
                {
                    IsInCheck = HardwareSettings.SocketsToCheck[socket],
                    IsReadingParametersSet = ReadingSocketsSettings.IsReadingParametersSet(socket),
                    IsMakeDecisionOperationsSet = ReadingSocketsSettings.IsImageProcessParametersMakeDecisionSet(socket),
                    IsWindowsCheckSet = ReadingSocketsSettings.IsImageProcessParametersWindowSet(socket)
                };
            }
            return configStatus;
        }
    }

    public class ConfigurationFillStatus
    {
        public bool IsStandardRecalculationSettingsSet;
        public bool IsRemoveDefectedPreformBlockConfigSet;
        public bool IsDBSettingsSet;
        public bool IsLCBParametersSet;
        public SocketParametersStatus[]? SocketParametersStatus;
        public override string ToString()
        {
            var sb = new StringBuilder();
            if (SocketParametersStatus != null)
            {
                sb.Append("(");
                sb.Append(String.Join(",", SocketParametersStatus.Select(p => p.ToString())));
                sb.Append(")");
            }
            sb.Append(IsStandardRecalculationSettingsSet ? "1" : "0");
            sb.Append(IsRemoveDefectedPreformBlockConfigSet ? "1" : "0");
            sb.Append(IsDBSettingsSet ? "1" : "0");
            sb.Append(IsLCBParametersSet ? "1" : "0");

            return sb.ToString();
        }
    }
    public class SocketParametersStatus
    {
        public bool IsInCheck;
        public bool IsReadingParametersSet;
        public bool IsWindowsCheckSet;
        public bool IsMakeDecisionOperationsSet;
        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.Append(IsInCheck ? "+" : "-");
            sb.Append((IsReadingParametersSet ? 4 : 0)
                + (IsWindowsCheckSet ? 2 : 0)
                + (IsMakeDecisionOperationsSet ? 1 : 0));
            return sb.ToString();
        }
    }
}
