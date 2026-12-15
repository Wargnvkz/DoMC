using DoMC.Classes;
using DoMC.UserControls;
using DoMCForms.Classes;
using DoMCLib.Classes;
using DoMCLib.Classes.Configuration.CCD;
using DoMCLib.Classes.Module.ArchiveDB;
using DoMCLib.Classes.Module.CCD;
using DoMCLib.Classes.Module.CCD.Commands.Classes;
using DoMCLib.Classes.Module.DB;
using DoMCLib.Classes.Module.LCB;
using DoMCLib.Classes.Module.LCB.Commands;
using DoMCLib.Classes.Module.RDPB;
using DoMCLib.Classes.Module.RDPB.Classes;
using DoMCLib.Configuration;
using DoMCLib.DB;
using DoMCLib.Tools;
using DoMCModuleControl;
using DoMCModuleControl.Logging;
using DoMCModuleControl.Modules;
using DoMCModuleControl.UI;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Windows.Forms.DataVisualization.Charting;
using WorkshopEquipmentData;
using static DoMCLib.Classes.Module.LCB.LCBModule;

namespace DoMC
{
    public partial class DoMCWorkModeInterface : Form, IDoMCSettingsUpdatedProvider, IMainUserInterface
    {
        int CardTimeout = 30000;
        volatile bool IsConfigurationLoadedSuccessfully;

        //Task WorkingThread;

        //ошибки устройств
        WorkingModule DevicesErrors;

        //работает ли устройство или мы его отключили вручную
        WorkingModule ActiveDevices;
        Dictionary<WorkingModule, PressButton> DevicesFlagButtons;

        //bool ForceStop;

        DateTime lastDrawCycleTime = DateTime.Now;
        DateTime lastErrorCheck = DateTime.Now;
        DateTime lastBoxRead = DateTime.MinValue;
        TimeSpan lastBoxReadTime = new TimeSpan(0, 2, 0);
        DateTime lastArchiveStatusRead;
        TimeSpan lastArchiveStatusReadTime = new TimeSpan(0, 0, 20);

        WorkStep WorkingStep = WorkStep.Stopped;
        long[] WorkingStepTime = new long[Enum.GetNames(typeof(WorkStep)).Count() + 1];

        IMainController Controller;
        ILogger WorkingLog;
        Observer observer;
        DoMCApplicationContext Context;
        DoMCForms.DoMCArchiveForm? archiveForm = null;

        CycleImagesCCD? CurrentCycleData;

        public event Func<object?, Task> SettingsUpdated;

        int CCDReadsFailed;
        int CCDReadsFailedMax = 5;
        DateTime CCDStart, CCDEnd;
        //bool WasErrorWhileWorking = false;
        public DoMCInterfaceDataExchangeErrors Errors = new DoMCInterfaceDataExchangeErrors();
        volatile bool wasSynchro = true;

        Timings Timings = new Timings();
        RDPBStatus RDPBCurrentStatus = new RDPBStatus();
        LCBStatus LCBStatus = new LCBStatus();
        ArchiveDBModuleStatus ArchiveDBModuleStatus = new ArchiveDBModuleStatus();
        //DBModuleStatus

        int MaxDegreeOfParallelism = 16;

        int DBCyclesCCDLeftInQueue = 0;
        (Exception, DateTime) LastDBException;
        //CancellationTokenSource WorkCancellationTokenSource;
        DateTime lastSavedConfiguration;
        int SaveTimeoutInSecodns = 300;

        volatile bool RDPBResult = true;
        volatile bool RDPBIsStarted = false;
        SynchronizationContext UIContext;
        //DoMCOperation CurrentOperation = DoMCOperation.Idle;
        PollingController WorkingProcessController;
        int MaxNumberOfCyclesInMemory;
        int[] LedToCCD = new int[] { 0, 3, 1, 4, 2, 5, 6, 9, 7, 10, 8, 11 };


        public DoMCWorkModeInterface()
        {
            InitializeComponent();

            var TotalRAM = MemoryInfo.GetAvailableRamInBytes();
            MaxNumberOfCyclesInMemory = (int)(TotalRAM * 0.7 / ((512 * 512 * 2) * 3 * 96));

            //Application.ThreadException += Application_ThreadException;

            MaxDegreeOfParallelism = Environment.ProcessorCount;
            UIContext = SynchronizationContext.Current;
            FillJournalMenu();

        }
        public async Task SetMainController(IMainController controller, object? data)
        {
            if (data == null || data is not DoMCLib.Classes.DoMCApplicationContext incomingContext)
            {
                throw new ArgumentException("Параметр должен быть типа DoMCLib.Classes.DoMCApplicationContext", nameof(data));
            }
            Context = incomingContext;
            //Context = (DoMCLib.Classes.DoMCApplicationContext)data;
            Controller = controller;
            WorkingLog = controller.GetLogger("Рабочий режим");
            observer = controller.GetObserver();
            //CurrentContext = config;
            WorkingLog.Add(LoggerLevel.Critical, "Запуск интерфейса настройки");
            observer.NotificationReceivers += Observer_NotificationReceivers;
            NotifyConfigurationUpdated();
            DevicesControlInit();
            PressAllDevicesButton();
            ShowDevicesButtonStatuses();
            LoadArchiveTab();
            await StartArchiveDB();
            WorkingProcessController = new PollingController(
                this,
                PrepareToStartWork,
                WorkProc,
                StopWork
                );
            Context?.WorkingState.SetRefreshWorkingForm(RefreshAll);
            Context?.WorkingState.SetStartWorkProc(StartWork);
            Context?.WorkingState.SetStopWorkProc(StopWork);
            nudAverageSocket.Value = 1;
            nudAveragePriod.Value = 2;

        }

        private void FillJournalMenu()
        {
            //tsmiLogsArchive
            var baseType = typeof(AbstractModuleBase);

            // Получаем текущую сборку и ищем типы
            var derivedTypes = AppDomain.CurrentDomain.GetAssemblies()
    .SelectMany(assembly => assembly.GetTypes())
    .Where(t => t.IsClass && !t.IsAbstract && t.IsSubclassOf(baseType))
    .ToList();
            foreach (var derivedType in derivedTypes)
            {
                var moduleName = derivedType.GetDescriptionOrName();
                var mi = new ToolStripMenuItem();
                mi.Text = moduleName;
                mi.Click += (sender, e) =>
                {
                    var dir = WorkingLog.GetModulePath(moduleName);
                    FileAndDirectoryTools.OpenFolder(dir);
                };
                tsmiLogsArchive.DropDownItems.Add(mi);
            }
        }
        private void RefreshAll()
        {
            this.Invoke(this.Refresh);
        }

        private async Task StartWork()
        {
            if (!this.Visible) return;
            await this.InvokeAsync(StartWorkingProcess);

        }
        private async Task StopWork()
        {
            if (!this.Visible) return;
            await this.InvokeAsync(StopWorkingProcess);
        }

        private async Task SetSocketQuantity(int socketQuantity)
        {
            await this.InvokeAsync(() =>
            {
                nudAverageSocket.Maximum = socketQuantity;
            });
        }

        private async Task Observer_NotificationReceivers(string EventName, object? data)
        {
            if (EventName == DoMCApplicationContext.ConfigurationUpdateEventName)
            {
                var config = data as DoMCLib.Configuration.ApplicationConfiguration;
                if (config == null) return;
                await ChangeWorkingSettings();
                archiveForm?.InvokeAsync(() => archiveForm?.SetParameters(config.HardwareSettings.ArchiveDBConfig.LocalDBPath, config.HardwareSettings.ArchiveDBConfig.ArchiveDBPath));
            }
            if (EventName.EndsWith($"{LEDCommandType.LEDSynchrosignalResponse}.{EventType.Received}"))
            {
                DateTime date;
                if (data == null)
                {
                    date = DateTime.Now;
                }
                else
                {
                    date = (DateTime)data;
                }
                LCBStatus.TimePreviousSyncSignalGot = LCBStatus.TimeOfLCBSynchrosignal;
                LCBStatus.TimeOfLCBSynchrosignal = date;
                wasSynchro = true;
                WorkingLog.Add(LoggerLevel.Critical, $"Пришел синхросигнал БУС.");
            }
            if (EventName.EndsWith($"{LEDCommandType.LEDStatusResponse}.{EventType.Received}"))
            {
                var les = (LEDEquipmentStatus)data!;
                LCBStatus.LEDStatus = les.LEDStatuses;
                LCBStatus.LastLedStatusesGotTime = DateTime.Now;
                WorkingLog.Add(LoggerLevel.Critical, $"Пришел статус светодиодов.");

            }
            var eventNameParts = EventName.Split(".");
            if (eventNameParts.Length >= 3)
            {
                if (eventNameParts[0] == nameof(DBModule))
                {
                    if (eventNameParts[1] == "CycleSave")
                    {
                        switch (eventNameParts[2])
                        {
                            case "Error":

                                LastDBException = ((Exception)data, DateTime.Now);
                                WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при сохранении цикла в БД");

                                break;

                            case "NonSaved":

                                DBCyclesCCDLeftInQueue = (int)data;

                                break;
                            default:
                                WorkingLog.Add(LoggerLevel.Critical, $"Цикл сохранен в БД.");
                                break;

                        }
                    }
                }
            }
            else
            {
                if (eventNameParts.Length == 2)
                {
                    if (eventNameParts[0] == typeof(ArchiveDBModule).Name)
                    {
                        switch (eventNameParts[1])
                        {
                            case "Error":
                                {
                                    ArchiveDBModuleStatus.LastErrorTime = DateTime.Now;
                                    ArchiveDBModuleStatus.LastError = data as Exception;

                                }
                                break;
                            case "Success":
                                {
                                    ArchiveDBModuleStatus.LastErrorTime = DateTime.MinValue;
                                    ArchiveDBModuleStatus.LastError = null;
                                }
                                break;
                            case "Delete":
                                {
                                    ArchiveDBModuleStatus.LastErrorTime = DateTime.MinValue;
                                    ArchiveDBModuleStatus.LastError = null;
                                }
                                break;
                        }
                    }
                }
            }
        }

        #region DeviceButtons
        private void DevicesControlInit()
        {
            //DeviceButtons = new PressButton[] { pbRDPB, pbLocalDB, pbRemoteDB };
            DevicesFlagButtons = new Dictionary<WorkingModule, DoMC.UserControls.PressButton>()
            {
                {WorkingModule.RDPB, pbRDPB},
                {WorkingModule.LocalDB, pbLocalDB},
                {WorkingModule.RemoteDB, pbRemoteDB},
                {WorkingModule.LCB, pbLCB }
            };
        }

        private void ShowDevicesButtonStatuses()
        {

            foreach (WorkingModule wm in Enum.GetValues(typeof(WorkingModule)))
            {
                if (DevicesErrors.HasFlag(wm))
                {
                    DevicesFlagButtons[wm].BackColor = Color.Red;

                }
                else
                {
                    DevicesFlagButtons[wm].BackColor = Color.LimeGreen;
                }
            }

        }

        private void GetIsDevicesButtonWorking()
        {
            ActiveDevices = 0;
            foreach (WorkingModule wm in Enum.GetValues(typeof(WorkingModule)))
            {
                if (DevicesFlagButtons[wm].IsPressed)
                {
                    ActiveDevices |= wm;
                }
            }
        }

        private void PressAllDevicesButton()
        {
            ActiveDevices = 0;
            foreach (WorkingModule wm in Enum.GetValues(typeof(WorkingModule)))
            {
                ActiveDevices |= wm;
            }
            SetWorkingStatusesOfDevicesButtons();
        }

        private void SetWorkingStatusesOfDevicesButtons()
        {
            foreach (WorkingModule wm in Enum.GetValues(typeof(WorkingModule)))
            {
                if (ActiveDevices.HasFlag(wm))
                {
                    DevicesFlagButtons[wm].IsPressed = true;
                }
                else
                {
                    DevicesFlagButtons[wm].IsPressed = false;
                }
            }
        }
        #endregion
        private void LoadArchiveTab()
        {
            archiveForm = new DoMCForms.DoMCArchiveForm(Controller, Context.Configuration.HardwareSettings.ArchiveDBConfig.LocalDBPath, Context.Configuration.HardwareSettings.ArchiveDBConfig.ArchiveDBPath);
            archiveForm.TopLevel = false;
            archiveForm.Parent = tbpArchive;
            archiveForm.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
            archiveForm.StartPosition = FormStartPosition.Manual;
            archiveForm.Location = new Point(0, 0);
            //tbpArchive.Scale(new SizeF(1f, 1f));
            archiveForm.Scale(new SizeF(1f, 1f));
            archiveForm.Size = new Size(tbpArchive.ClientSize.Width, tbpArchive.ClientSize.Height);
            archiveForm.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top | AnchorStyles.Bottom;
            archiveForm.Visible = true;

        }

        /*private void Application_ThreadException(object sender, System.Threading.ThreadExceptionEventArgs e)
        {
            WorkingLog.Add(LoggerLevel.Critical, "Необработанное исключение: ", e.Exception);
            if (e.Exception is DoMCException)
            {
                DoMCForms.Dialogs.DisplayMessage.Show(e.Exception.Message, "Ошибка");
            }
            else
            {
                DoMCForms.Dialogs.DisplayMessage.Show(e.Exception.Message + "\r\n" + e.Exception.StackTrace, "Ошибка");
            }
        }*/

        private async void btnStartStop_Click(object sender, EventArgs e)
        {
            WorkingLog.Add(LoggerLevel.Critical, "Нажата кнопка Пуск");

            if (WorkingProcessController.IsRunning)
            {
                Context.WorkingState.LastStopReason = StopReason.Manual;
                await StopWorkingProcess();
            }
            else
            {
                await StartWorkingProcess();
            }
        }

        private async Task StopWorkingProcess()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Остановливаем работу");
            await WorkingProcessController.StopAsync();
            Context.WorkingState.IsRunning = false;
            MenuEnableSwitch(true);

        }
        private async Task StartWorkingProcess()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Начинаем работу");
            Context.WorkingState.SocketStatuses = new SocketStatuses(96);
            WorkingLog.Add(LoggerLevel.FullDetailedInformation, "Заполняем средние эталонов по гнездам");
            Context.WorkingState.AveragesOfStandards = DisplayAverageCalculationTools.GetAverageStandards(Context.Configuration);

            //WorkCancellationTokenSource = new CancellationTokenSource();
            GetIsDevicesButtonWorking();
            if (!await WorkingProcessController.StartAsync())
            {
                await StartFailed();
                Context.WorkingState.IsRunning = false;
                MenuEnableSwitch(true);
            }
            else
            {
                Context.WorkingState.IsRunning = true;
                MenuEnableSwitch(false);
            }

        }

        private void MenuEnableSwitch(bool enable)
        {
            miLoadStandard.Enabled = enable;
            miCreateNewStandard.Enabled = enable;
            tsmiLogsArchive.Enabled = enable;
        }


        private async Task<bool> PrepareToStartWork()
        {

            string ErrorMsg;
            ResetTemporaryStatistics();
            IsConfigurationLoadedSuccessfully = false;
            Errors.CCDNotRespond = false;
            WorkingLog.Add(LoggerLevel.Critical, "Загрузка конфигурации гнезд");
            // CurrentOperation = DoMCOperation.StartCCD;
            if (!(await DoMCEquipmentCommands.StartCCD(Controller, Context, WorkingLog) is var startResult && startResult.Item1))
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при подключении к платам ПЗС");
                Errors.CCDNotRespond = true;
                Context.WorkingState.LastStopReason = StopReason.CCDFailure;
                Context.WorkingState.CCDCardsFails = startResult.Item2.CardsNotAnswered();
                DoMCNotAbleLoadConfigurationErrorMessage();
                return false;
            }

            //CurrentOperation = DoMCOperation.SettingReadingParameters;
            if (!(await DoMCEquipmentCommands.LoadCCDReadingParametersConfiguration(Controller, Context, WorkingLog) is var loadParamsResult && loadParamsResult.Item1))
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка загрузки параметров чтения гнезд. Остановка работы");
                Errors.CCDNotRespond = true;
                Context.WorkingState.LastStopReason = StopReason.CCDFailure;
                Context.WorkingState.CCDCardsFails = loadParamsResult.Item2.CardsNotAnswered();
                DoMCNotAbleLoadConfigurationErrorMessage();
                return false;
            }

            //CurrentOperation = DoMCOperation.SettingExposition;
            if (!(await DoMCEquipmentCommands.LoadCCDExpositionConfiguration(Controller, Context, WorkingLog) is var loadExpositionResult && loadExpositionResult.Item1))
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка загрузки экспозиции. Остановка работы");
                Errors.CCDNotRespond = true;
                Context.WorkingState.LastStopReason = StopReason.CCDFailure;
                Context.WorkingState.CCDCardsFails = loadExpositionResult.Item2.CardsNotAnswered();
                DoMCNotAbleLoadConfigurationErrorMessage();
                return false;
            }

            //CurrentOperation = DoMCOperation.SetFastReading;
            if (!(await DoMCEquipmentCommands.SetFastRead(Controller, Context, WorkingLog) is var setFastReadResult && setFastReadResult.Item1))
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при подключении к платам ПЗС");
                Errors.CCDNotRespond = true;
                Context.WorkingState.LastStopReason = StopReason.CCDFailure;
                Context.WorkingState.CCDCardsFails = setFastReadResult.Item2.CardsNotAnswered();
                DoMCNotAbleLoadConfigurationErrorMessage();
                return false;
            }


            Errors.LCBDoesNotRespond = false;
            if (ActiveDevices.HasFlag(WorkingModule.LCB))
            {
                if (!await StartLCB())
                {
                    Errors.LCBDoesNotRespond = true;
                    Context.WorkingState.LastStopReason = StopReason.LCBFailure;
                    DoMCNotAbleLoadConfigurationErrorMessage();
                    return false;
                }
                else
                {
                    Errors.LCBDoesNotRespond = false;
                }
            }
            IsConfigurationLoadedSuccessfully = true;
            if (ActiveDevices.HasFlag(WorkingModule.LocalDB))
            {
                //CurrentOperation = DoMCOperation.SetDBConfiguration;
                await SetDBConfiguration();
                // CurrentOperation = DoMCOperation.StartDB;
                await StartDB();
                Errors.NoLocalSQL = false;
            }
            else
            {
                Errors.NoLocalSQL = true;
            }


            if (ActiveDevices.HasFlag(WorkingModule.RDPB))
            {
                if (!await StartRDPB())
                {
                    Context.WorkingState.LastStopReason = StopReason.Prepare;
                    return false;
                }
            }

            await SetArchiveDBConfiguration();
            await StartArchiveDB();

            pbStartStop.Text = "Стоп";
            pbStartStop.BackColor = Color.Green;

            IsConfigurationLoadedSuccessfully = true;
            return true;
        }



        private async Task StopWork(WorkingStatus status)
        {
            //if (WorkCancellationTokenSource == null) return;
            //WorkCancellationTokenSource?.Cancel();
            WorkingLog.Add(LoggerLevel.Critical, "Остановка работы");
            Context.IsInWorkingMode = false;
            pbStartStop.Text = "Пуск";

            if (status != WorkingStatus.Error)
            {
                pbStartStop.BackColor = SystemColors.Control;
            }
            else
            {
                pbStartStop.BackColor = Color.OrangeRed;
            }


            //InterfaceDataExchange.SendCommand(ModuleCommand.DBStop);
            //WorkingLog.Add(LoggerLevel.Critical, "Остановка базы данных архива");
            // InterfaceDataExchange.SendCommand(ModuleCommand.ArchiveDBStop);


            pbStartStop.IsPressed = false;
            await StopModules();
        }

        public async Task StartFailed()
        {
            //WorkCancellationTokenSource.Cancel();


            /*await new DoMCLib.Classes.Module.CCD.Commands.StopCommand(MainController, MainController.GetModule(typeof(CCDCardDataModule))).ExecuteCommandAsync(Context);
            await new DoMCLib.Classes.Module.LCB.Commands.LCBStopCommand(MainController, MainController.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
            await new DoMCLib.Classes.Module.RDPB.Commands.RDPBStopCommand(MainController, MainController.GetModule(typeof(RDPBModule))).ExecuteCommandAsync();
            */
            pbStartStop.BackColor = Color.Red;
            pbStartStop.IsPressed = false;
            await StopModules();

        }
        #region Start Procedures


        private async Task<bool> StartLCB()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Запуск модуля БУС и загрузка конфигурации");

            //CurrentOperation = DoMCOperation.StartLCB;
            if (!await DoMCEquipmentCommands.StartLCB(Controller, WorkingLog))
            {
                WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при запуске БУС. Остановка работы");
                return false;
            }

            if (!await DoMCEquipmentCommands.SetLCBMovementConfiguration(Controller, Context, WorkingLog))
            {
                WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при установке параметров движения БУС. Остановка работы");
                return false;

            }
            if (!await DoMCEquipmentCommands.SetLCBCurrentConfiguration(Controller, Context, WorkingLog))
            {
                WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при установке тока светодиодов БУС. Остановка работы");
                return false;

            }

            if (!await new DoMCLib.Classes.Module.LCB.Commands.SetLCBWorkModeCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync())
            {
                WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при запуске БУС в работу. Остановка работы");
                return false;
            }
            LCBStatus.IsRunning = true;
            return true;
        }
        private async Task<bool> SetRDPBParameters()
        {
            return await new DoMCLib.Classes.Module.RDPB.Commands.SendConfigurationToModuleCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync(Context.Configuration);
        }

        private async Task<bool> StartRDPB()
        {
            string ErrorMsg = "";
            WorkingLog.Add(LoggerLevel.Critical, "Установка параметров работы бракёра");

            //CurrentOperation = DoMCOperation.SetRDPBConfiguration;
            if (!await SetRDPBParameters())
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при параметров работы бракёра");
                return false;
            }
            WorkingLog.Add(LoggerLevel.Critical, "Запуск модуля бракёра");
            try
            {
                //CurrentOperation = DoMCOperation.StartRDPB;
                await new DoMCLib.Classes.Module.RDPB.Commands.RDPBStartCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync();
                RDPBIsStarted = true;
            }
            catch { RDPBIsStarted = false; }
            WorkingLog.Add(LoggerLevel.FullDetailedInformation, $"RDPBCurrentStatus.IsStarted={RDPBIsStarted}");
            if (!RDPBIsStarted)
            {
                ErrorMsg = "Ошибка при запуске модуля бракёра";
                WorkingLog.Add(LoggerLevel.Critical, ErrorMsg);
                DevicesErrors |= WorkingModule.RDPB;
                if (ActiveDevices.HasFlag(WorkingModule.RDPB))
                {
                    WorkingLog.Add(LoggerLevel.Critical, "Остановка работы");
                    DoMCShowErrorMessage(ErrorMsg);
                    return false;
                }
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка пропущена");
            }
            DevicesErrors &= ~WorkingModule.RDPB;
            var coolingBlocks = Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.CoolingBlocksQuantity;
            WorkingLog.Add(LoggerLevel.Critical, $"Установка количества охлаждающих блоков: {coolingBlocks}");
            RDPBCurrentStatus.CoolingBlocksQuantity = coolingBlocks;

            //CurrentOperation = DoMCOperation.SettingRDPBCoolingBlocks;
            RDPBCurrentStatus = await new DoMCLib.Classes.Module.RDPB.Commands.SetCoolingBlockQuantityCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync(coolingBlocks);
            WorkingLog.Add(LoggerLevel.Critical, "Включение бракера");

            await new DoMCLib.Classes.Module.RDPB.Commands.TurnOnCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync();
            return true;

        }


        public async Task StartArchiveDB()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Запуск модуля архивирования");
            //CurrentOperation = DoMCOperation.StartArchiveDB;
            await new DoMCLib.Classes.Module.ArchiveDB.Commands.StartCommand(Controller, Controller.GetModule(typeof(ArchiveDBModule))).ExecuteCommandAsync();
        }

        public async Task SetArchiveDBConfiguration()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Установка параметров работы модуля архива");
            try
            {
                await new DoMCLib.Classes.Module.ArchiveDB.Commands.SetConfigurationCommand(Controller, Controller.GetModule(typeof(ArchiveDBModule))).ExecuteCommandAsync(Context.Configuration.HardwareSettings.ArchiveDBConfig);
            }
            catch { }
        }


        public async Task StartDB()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Запуск модуля базы данных");
            await new DoMCLib.Classes.Module.DB.Commands.StartCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync();
        }

        public async Task<bool> SetDBConfiguration()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Установка параметров работы модуля базы данных");
            return await new DoMCLib.Classes.Module.DB.Commands.SetConfigurationCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync(Context.Configuration.HardwareSettings.ArchiveDBConfig.LocalDBPath);
        }

        #endregion
        #region Stop procedures

        private async Task<bool> StopCCD()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля плат CCD");
            try
            {
                await new DoMCLib.Classes.Module.CCD.Commands.StopCommand(Controller, Controller.GetModule(typeof(CCDCardDataModule))).ExecuteCommandAsync(Context);
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при остановке модуля плат CCD", ex);
                return false;
            }
            return true;
        }

        private async Task<bool> StopLCB()
        {
            if (!LCBStatus.IsRunning) return true;
            WorkingLog.Add(LoggerLevel.Critical, "Перевод БУС в режим настройки");
            try
            {
                await new DoMCLib.Classes.Module.LCB.Commands.SetLCBNonWorkModeCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при переводе БУС в режим настройки", ex);
                return false;
            }
            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля БУС");
            try
            {
                await new DoMCLib.Classes.Module.LCB.Commands.LCBStopCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при остановке модуля БУС", ex);
                return false;
            }
            LCBStatus.IsRunning = false;
            return true;
        }

        private async Task<bool> StopRDPB()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Выключение бракёра");
            if (!RDPBIsStarted)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Бракёр не был включен");
                return true;
            }
            RDPBIsStarted = false;
            try
            {
                await new DoMCLib.Classes.Module.RDPB.Commands.TurnOffCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при выключении бракёра", ex);
                return false;
            }

            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля бракёра");
            try
            {
                await new DoMCLib.Classes.Module.RDPB.Commands.RDPBStopCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при остановке модуля бракёра", ex);
                return false;
            }
            return true;

        }
        private async Task<bool> StopDB()
        {

            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля базы данных");
            try
            {
                await new DoMCLib.Classes.Module.DB.Commands.StopCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при остановке модуля базы данных", ex);
                return false;
            }
            return true;
        }
        private async Task<bool> StopArchiveDB()
        {

            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля архива");
            try
            {
                await new DoMCLib.Classes.Module.ArchiveDB.Commands.StopCommand(Controller, Controller.GetModule(typeof(ArchiveDBModule))).ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при остановке модуля архива", ex);
                return false;
            }
            return true;
        }
        private async Task StopModules()
        {
            WorkingLog.Add(LoggerLevel.FullDetailedInformation, "Остановка модулей");
            await StopCCD();
            await StopLCB();
            await StopRDPB();
            await StopDB();
            await StopArchiveDB();

        }

        #endregion

        public async Task<bool> GetArchiveDBModuleStatus()
        {
            if (Controller == null) return false;
            return ArchiveDBModuleStatus.IsStarted = await new DoMCLib.Classes.Module.ArchiveDB.Commands.GetWorkingStatusCommand(Controller, Controller.GetModule(typeof(ArchiveDBModule))).ExecuteCommandAsync();
        }

        private void DoMCShowErrorMessage(string Text)
        {
            MessageBox.Show(Text, "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        private async Task<WorkingStatus> WorkProc(CancellationToken ct)
        {
            WorkingLog.Add(LoggerLevel.Critical, "Начало чтения");
            CCDReadsFailed = 0;
            RDPBCurrentStatus.PreviousDirection = RDPBTransporterSide.NotSet;
            LCBStatus.TimePreviousSyncSignalGot = null;
            var sw = new Stopwatch();
            sw.Start();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    WorkingLog.Add(LoggerLevel.Critical, "--------------- Начало цикла чтения ---------------");

                    //Алгоритм
                    //Запускаю ожидание синхроимпульса
                    // (авто)Получение синхросигнала от БУС
                    //Жду ответа от платы, что изображения прочитаны
                    // (авто) получение статуса светодиодов
                    //Проверка получены ли данные по светодиодам
                    // Если нет - Ошибка получения данных по светодиодам, пропустить проверку, сказать, что все преформы хорошие
                    // Если да, проверяем все ли светодиоды горят, если нет выдаем ошибку и проверяем без этих светодиодов
                    // Проверяем изображения и замеряем время
                    // если за время проверки пришел еще один синхросигнал, то все плохо, программа не успевает
                    // сохранить статусы изображений, чтобы показать их
                    // если есть ошибка, сказать бракеру заблокировать этот съем
                    // поставить в очередь на запись
                    //

                    var startCycle = sw.ElapsedTicks;
                    WorkingStep = WorkStep.Prepare;
                    WorkingStepTime[(int)WorkStep.Prepare] = sw.ElapsedTicks;
                    WorkingLog.Add(LoggerLevel.Critical, "Подготовка к чтению");
                    // Инициализация данных текущего цикла
                    var CurrentCycleCCD = new CycleImagesCCD();
                    CurrentCycleCCD.Differences = new short[Context.Configuration.HardwareSettings.SocketQuantity][,];
                    CurrentCycleCCD.CurrentImages = new short[Context.Configuration.HardwareSettings.SocketQuantity][,];
                    CurrentCycleCCD.StandardImages = new short[Context.Configuration.HardwareSettings.SocketQuantity][,];
                    CurrentCycleCCD.IsSocketGood = new bool[Context.Configuration.HardwareSettings.SocketQuantity];
                    CurrentCycleCCD.IsSocketHasImage = new bool[Context.Configuration.HardwareSettings.SocketQuantity];

                    CurrentCycleCCD.SocketsToCheck = new bool[96];
                    Array.Copy(Context.Configuration.HardwareSettings.SocketsToCheck, CurrentCycleCCD.SocketsToCheck, 96);

                    // Если рабочий режим не запущен или система не может работать, потому что не загружена конфигурация, останавливаем и выходим с ошибкой
                    if (!IsConfigurationLoadedSuccessfully)
                    {
                        return WorkingStatus.Error;

                    }

                    WorkingStep = WorkStep.WaitForSyncroSignal;
                    WorkingStepTime[(int)WorkStep.WaitForSyncroSignal] = sw.ElapsedTicks;

                    bool WasLastOperationSuccessful = true;

                    // сохраняем для проверки был ли синхросигнал
                    var synchrosignalTimeBeforeCCDRead = LCBStatus.TimeOfLCBSynchrosignal;

                    CCDStart = DateTime.Now;
                    WorkingLog.Add(LoggerLevel.Critical, "Запуск ожидания результатов чтения");

                    //Запрашиваем чтение ПЗС матриц по внешнему имульсу
                    //WasLastOperationSuccessful = CurrentContext.ReadSockets(MainController, WorkingLog, true);


                    var readResult = await new DoMCLib.Classes.Module.CCD.Commands.SendReadAllSocketsWithExternalSignalCommand(Controller, Controller.GetModule(typeof(CCDCardDataModule))).ExecuteCommandAsync(Context);
                    Context.WorkingState.CCDCardsFails = readResult.CardsNotAnswered();
                    WasLastOperationSuccessful = Context.WorkingState.CCDCardsFails.Count == 0;
                    //WasLastOperationSuccessful = Context.ReadSockets(MainController, WorkingLog, true, out CCDCardDataCommandResponse resdResult, cancellationTokenSource: WorkCancellationTokenSource);

                    //Ждем пока произойдет чтение
                    CCDEnd = DateTime.Now;

                    WorkingStep = WorkStep.ReadingSocketsCompleted;
                    WorkingStepTime[(int)WorkStep.ReadingSocketsCompleted] = sw.ElapsedTicks;

                    // Если таймаут то говорим, что ошибка и выходим
                    if (!WasLastOperationSuccessful && ActiveDevices.HasFlag(WorkingModule.LCB))
                    {
                        WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при чтении данных гнезд. Чтение не завершено.");
                        WorkingLog.Add(LoggerLevel.Critical, "Чтение состояния БУС");

                        try
                        {
                            var Status = await new DoMCLib.Classes.Module.LCB.Commands.GetLCBEquipmentStatusCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();


                            //var LCBres = MainController.CreateCommandInstance(typeof(LCBModule.GetLCBEquipmentStatusCommand)).Wait(null, 2, out LEDEquipmentStatus Status);

                            // если БУС - Авария
                            if (Status.Outputs[3])
                            {
                                WorkingLog.Add(LoggerLevel.Critical, "БУС авария");
                                if (Status.Inputs[6])
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, "Маячки спрятаны. Остановка БУС");
                                    try
                                    {
                                        await new DoMCLib.Classes.Module.LCB.Commands.SetLCBNonWorkModeCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
                                    }
                                    catch (Exception ex)
                                    {
                                        WorkingLog.Add(LoggerLevel.Critical, "Не удалось остановить работу БУС. ", ex);
                                        Errors.CCDNotRespond = true;
                                        Errors.LCBDoesNotRespond = true;

                                    }
                                    WorkingLog.Add(LoggerLevel.Critical, "Маячки спрятаны. Перезапуск");
                                    try
                                    {
                                        await new DoMCLib.Classes.Module.LCB.Commands.SetLCBWorkModeCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
                                    }
                                    catch (Exception ex)
                                    {
                                        WorkingLog.Add(LoggerLevel.Critical, "Не удалось запустить БУС в работу. ", ex);
                                        Errors.CCDNotRespond = true;
                                        Errors.LCBDoesNotRespond = true;
                                    }
                                    continue;
                                }
                                else
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, "Маячки выдвинуты. Остановка работы");
                                    Errors.CCDNotRespond = true;
                                    Errors.LCBDoesNotRespond = true;
                                    Context.WorkingState.LastStopReason = StopReason.LCBBeaconFailure;
                                    return WorkingStatus.Error;
                                }
                            }
                            else
                            {
                                Errors.CCDNotRespond = true;
                                Errors.LCBDoesNotRespond = false;
                                WorkingLog.Add(LoggerLevel.Critical, "БУС - OK");
                            }

                        }
                        catch (Exception ex)
                        {
                            WorkingLog.Add(LoggerLevel.Critical, "БУС не ответил");
                            Errors.CCDNotRespond = true;
                            Errors.LCBDoesNotRespond = true;
                            Context.WorkingState.LastStopReason = StopReason.LCBFailure;
                            return WorkingStatus.Error;
                        }

                        if (CCDReadsFailed >= CCDReadsFailedMax)
                        {
                            WorkingLog.Add(LoggerLevel.Critical, "Ошибка при чтении данных гнезд. Чтение не завершено. Остановка.");
                            Errors.CCDNotRespond = true;
                            Context.WorkingState.LastStopReason = StopReason.CCDFailure;
                            return WorkingStatus.Error;
                        }
                        else
                        {
                            CCDReadsFailed++;
                            //wait for syncrosignal
                            WorkingLog.Add(LoggerLevel.Critical, $"Увеличение счетчика ошибок. Ошибок: {CCDReadsFailed}");

                            WorkingLog.Add(LoggerLevel.Critical, $"Ожидание синхросигнала");
                            //ждать синхросигнал за таймаут чтения
                            wasSynchro = false;
                            var start = DateTime.Now;
                            while ((DateTime.Now - start).TotalSeconds < Context.Configuration.HardwareSettings.Timeouts.WaitForCCDCardAnswerTimeoutInSeconds && !wasSynchro)
                            {
                                if (ct.IsCancellationRequested) return WorkingStatus.Canceled;
                            }


                            if (wasSynchro)
                            {
                                WorkingLog.Add(LoggerLevel.Critical, $"Синхросигнал получен");
                            }
                            else
                            {
                                if (Errors.LCBDoesNotRespond)
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, $"Синхросигнал не получен. Ошибка работы БУС?");
                                }
                                else
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, $"Синхросигнал не получен. Машина стоит?");
                                }
                            }

                            continue;

                        }
                    }
                    else
                    {
                        CCDReadsFailed = 0;
                    }
                    //если успешно, то ошибки нет
                    Errors.CCDNotRespond = false;

                    /*var synchrotimeOnCCD = InterfaceDataExchange.CardsConnection.TimeSinceLastSynchrosignalOnCCD();
                    WorkingLog.Add(LoggerLevel.Critical, String.Join(" ", synchrotimeOnCCD.Select(s => s / 1000d)));*/


                    //Фиксируем момент, когда закончилось чтение изображений
                    //InterfaceDataExchange.CurrentCycleCCD.CycleCCDDateTime = DateTime.Now;

                    var synchrosignalTimeAfterCCDRead = LCBStatus.TimeOfLCBSynchrosignal;
                    //проверяем пришел ли нам синхросигнал от БУС во время чтения гнезд
                    if (synchrosignalTimeAfterCCDRead == synchrosignalTimeBeforeCCDRead)
                    {
                        //Если нет, то выставляем ошибку и время синхроимульса ставим, как время получения изображений
                        // Тест: Синхроимпульс не ставим, а пропускаем этот съем
                        Errors.LCBDoesNotSendSync = true;
                        Errors.MissedSyncrosignalCounter++;
                        LCBStatus.TimePreviousSyncSignalGot = LCBStatus.TimeOfLCBSynchrosignal;
                        LCBStatus.TimeSyncSignalGotForShowInCycle = CCDStart.AddSeconds((CCDEnd - CCDStart).TotalSeconds / 2);
                        WorkingLog.Add(LoggerLevel.Critical, $"Не обнаружен синхросигнал. Устанавливаем время синхросигнала в {LCBStatus.TimeSyncSignalGotForShowInCycle:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                    }
                    else
                    {
                        //Если пришел, то ошибку убираем
                        Errors.LCBDoesNotSendSync = false;
                        Errors.MissedSyncrosignalCounter = 0;
                        if (LCBStatus.TimeOfLCBSynchrosignal == DateTime.MinValue)
                        {
                            LCBStatus.TimeSyncSignalGotForShowInCycle = CCDStart.AddSeconds((CCDEnd - CCDStart).TotalSeconds / 2);
                            WorkingLog.Add(LoggerLevel.Critical, $"Синхросигнал был, но его время неизвестно. Устанавливаем время синхросигнала в {LCBStatus.TimeSyncSignalGotForShowInCycle:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                        }
                        else
                        {
                            LCBStatus.TimeSyncSignalGotForShowInCycle = LCBStatus.TimeOfLCBSynchrosignal;
                        }
                    }
                    var CycleCCDDateTime = LCBStatus.TimeSyncSignalGotForShowInCycle;

                    //Если прошло меньше 1 секунды между синхросигналом и ответом о завершении, то в программе ошибка
                    WorkingLog.Add(LoggerLevel.Critical, $"Время начала чтения: {CCDStart:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                    WorkingLog.Add(LoggerLevel.Critical, $"Время синхросигнала БУС: {LCBStatus.TimeOfLCBSynchrosignal:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                    WorkingLog.Add(LoggerLevel.Critical, $"Время синхросигнала для цикла: {CycleCCDDateTime:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                    WorkingLog.Add(LoggerLevel.Critical, $"Время завершения чтения: {CCDEnd:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                    /*if (Math.Abs((CCDEnd - CCDStart).TotalSeconds) < 1)
                    {

                        WorkingLog.Add(LoggerLevel.Critical, "Программная ошибка при проверке на готовность данных");
                        WorkingLog.Add(LoggerLevel.Critical, $"Статус модуля: {InterfaceDataExchange.CCDDataEchangeStatuses.ModuleStatus}");
                        WorkingLog.Add(LoggerLevel.Critical, $"Шаг модуля: {InterfaceDataExchange.CCDDataEchangeStatuses.ModuleStep}");

                        InterfaceDataExchange.CardsConnection.WriteSocketStatusLog(WorkingLog, "Статусы гнезд перед посылкой на чтение изображения");
                    }*/

                    //WorkingLog.Add(LoggerLevel.Critical, "Эталоны 3: " + InterfaceDataExchange.SocketStandardExist());

                    WorkingStep = WorkStep.StartReadingImages;
                    WorkingStepTime[(int)WorkStep.StartReadingImages] = sw.ElapsedTicks;

                    WorkingLog.Add(LoggerLevel.Critical, "Запрос на получение изображений гнезд");
                    GetImageDataCommandResponse getImageResult = null;
                    //Запрашиваем сами изображения гнезд
                    try
                    {
                        getImageResult = await new DoMCLib.Classes.Module.CCD.Commands.CCDAllSocketsImagesCommand(Controller, Controller.GetModule(typeof(CCDCardDataModule))).ExecuteCommandAsync(Context);
                        Context.WorkingState.CCDCardsFails = getImageResult.CardsNotAnswered();
                    }
                    catch
                    {

                    }
                    WasLastOperationSuccessful = (getImageResult?.CardsNotAnswered().Count ?? 0) == 0;// .completedSuccessfully.All(c => c);


                    WorkingStep = WorkStep.ReadingImagesCompleted;
                    WorkingStepTime[(int)WorkStep.ReadingImagesCompleted] = sw.ElapsedTicks;

                    //если не получили или в модуле ПЗС ошибка, то выставляем ошибку
                    if (!WasLastOperationSuccessful || getImageResult == null)
                    {
                        WorkingLog.Add(LoggerLevel.Critical, "Ошибка при получении изображения.");// Остановка");
                        Errors.CCDNotRespond = true;
                        Context.WorkingState.LastStopReason = StopReason.CCDFailure;

                        WorkingLog.Add(LoggerLevel.Critical, "Полученные кадры гнезд:");
                        try
                        {
                            for (int i = 0; i < 16; i++)
                            {
                                StringBuilder sb = new StringBuilder();
                                for (int j = 0; j < 6; j++)
                                {
                                    var socketNum = j * 16 + i + 1;
                                    sb.Append((getImageResult?[socketNum]?.ImageData ?? null) != null ? "+" : " ");
                                    sb.Append("  ");
                                }
                                WorkingLog.Add(LoggerLevel.Critical, sb.ToString());
                                if (i == 7) WorkingLog.Add(LoggerLevel.Critical, "");
                            }
                        }
                        catch { }


                        continue;

                    }
                    else
                    {
                        WorkingLog.Add(LoggerLevel.Critical, "Изображения получены");
                    }

                    var synchrosignalTimeAfterCCDImagesGot = LCBStatus.TimeOfLCBSynchrosignal;
                    if (synchrosignalTimeAfterCCDImagesGot != synchrosignalTimeAfterCCDRead)
                    {
                        Errors.NotEnoughTimeToGetCCD = true;
                        WorkingLog.Add(LoggerLevel.Critical, $"Был получен еще один синхросигнал. Время: {LCBStatus.TimeOfLCBSynchrosignal:dd-MM-yyyy HH\\:mm\\:ss.fff}");

                    }
                    else
                    {
                        Errors.NotEnoughTimeToGetCCD = false;
                    }

                    // иначе все хорошо и ошибки нет
                    Errors.CCDNotRespond = false;
                    // проверяем есть ли что-нибудь в изображениях


                    //если нет, то ошибка и выходим
                    if (getImageResult == null)
                    {
                        WorkingLog.Add(LoggerLevel.Critical, "Изображения не получены.");// Остановка");
                        Errors.CCDFrameNotReceived = true;
                        //InterfaceDataExchange.IsWorkingModeStarted = false;
                        //InterfaceDataExchange.WasErrorWhileWorking = true;
                        //break;
                    }
                    else
                    {
                        //иначе все ок, ошибки нет
                        Errors.CCDFrameNotReceived = false;
                    }

                    //сохраняем изображения в данные текущего цикла

                    CurrentCycleCCD.CurrentImages = new short[96][,];

                    for (int i = 0; i < 96; i++)
                    {
                        CurrentCycleCCD.CurrentImages[i] = getImageResult[i]?.Image ?? null;
                    }
                    //CurrentCycleCCD.CurrentImages = getImageResult?.Data?.Select(d => d?.Image ?? null).ToArray() ?? new short[0][,];

                    //если получены данные о состоянии светодиодов, то
                    if (LCBStatus.LastLedStatusesGotTime >= LCBStatus.TimeSyncSignalGotForShowInCycle)
                    {
                        Errors.LEDStatusGettingError = false;
                    }
                    else
                    {
                        Errors.LEDStatusGettingError = true;
                        LCBStatus.LEDStatus = new bool[12];
                    }

                    var BlockLedStatus = new bool[LedToCCD.Length];
                    for (int i = 0; i < LedToCCD.Length; i++)
                    {
                        BlockLedStatus[i] = LCBStatus.LEDStatus[LedToCCD[i]];
                    }
                    LCBStatus.LEDStatus = BlockLedStatus;
                    Context.WorkingState.LEDCCDFails = LCBStatus.LEDStatus.Select((s, i) => new
                    {
                        LedLine = i,
                        CCDCard = LedToCCD[i],
                        val = s
                    }).Where(f => !f.val).Select(f => (f.LedLine, f.CCDCard)).ToList();

                    if (!Errors.CCDFrameNotReceived)
                    {
                        WorkingStep = WorkStep.SearchForDefectedPreforms;
                        WorkingStepTime[(int)WorkStep.SearchForDefectedPreforms] = sw.ElapsedTicks;

                        Timings.CCDImagesProcessStarted = DateTime.Now;

                        // проверяем есть ли статусы и устанавливаем статусы линеек светодиодов в данных текущего цикла
                        // и устанавливаем время синхросигнала
                        CurrentCycleCCD.SetLEDStatuses(BlockLedStatus);
                        CurrentCycleCCD.SetLCBSyncroSignal(LCBStatus.TimeSyncSignalGotForShowInCycle);
                        ImageProcessParameters[] IPParray = new ImageProcessParameters[Context.Configuration.HardwareSettings.SocketQuantity];

                        for (int i = 0; i < Context.Configuration.HardwareSettings.SocketQuantity; i++)
                        {
                            IPParray[i] = Context.Configuration.ReadingSocketsSettings.CCDSocketParameters[i].ImageCheckingParameters.Clone();

                        }

                        CurrentCycleCCD.SetImageProcessParameters(IPParray);


                        // сохраняем время синхроимпульса до начала обработки, для определения будет ли еще один синхроимульс во время обработки,
                        // т.е. хватает ли нам времени на обработку
                        var beforeSync = LCBStatus.TimeSyncSignalGotForShowInCycle; // Время получения сихроимпульса

                        // замеряем время  обработки
                        Timings.ImageProcessStart = sw.ElapsedTicks;
                        Errors.ImageProcessError = false;

                        //Тестовое значение, чтобы не запутаться в потоках
                        //InterfaceDataExchange.MaxDegreeOfParallelism = 1;
                        //распараллеливаем процесс


                        WorkingLog.Add(LoggerLevel.Information, "Поиск отклонений в гнездах");

                        //сохраняем изображения эталонов во все гнезда
                        SetStandardForAllCurrentCCDSockets(CurrentCycleCCD);
                        //Проверяем есть ли изображения и получаем среднее, если гнездо рабочее
                        var averagesOfSocketImages = CheckIfSocketsHasImageAndGetAverage(CurrentCycleCCD);
                        WorkingLog?.Add(LoggerLevel.FullDetailedInformation,
                            $"AVGDIAG GRAPH цикл {LCBStatus.TimeSyncSignalGotForShowInCycle:HH:mm:ss.fff}: " +
                                string.Join(" ", averagesOfSocketImages.Select((v, i) => $"{i + 1}={v}")));
                        //Добавляем значение в буффер средних для отображения
                        Context.WorkingState.AddNewAverageOfCycle(LCBStatus.TimeSyncSignalGotForShowInCycle, averagesOfSocketImages).FireAndForget();

                        var IsAllHaveImages = CurrentCycleCCD.IsSocketHasImage.All(p => p);

                        var cfgStatus = Context.Configuration.GetConfigurationFillStatus();
                        WorkingLog.Add(LoggerLevel.FullDetailedInformation, "Настройки гнезд: " + cfgStatus.ToString());

                        WorkingLog.Add(LoggerLevel.Critical, "Наличие эталонов: " + System.String.Join("", CurrentCycleCCD.StandardImages.Select((si, i) => $"{(si == null ? 0 : 1)}{(i % 8 == 7 ? " " : "")}")));

                        WorkingLog.Add(LoggerLevel.Critical, "Наличие изображений: " + System.String.Join("", CurrentCycleCCD.CurrentImages.Select((ci, i) => $"{(ci == null ? 0 : 1)}{(i % 8 == 7 ? " " : "")}")));
                        WorkingLog.Add(LoggerLevel.Critical, "Наличие изображений по платам: " + System.String.Join("", CurrentCycleCCD.CurrentImages.Select((ci, i) => new { CardSocket = new TCPCardSocket(Context.EquipmentSocket2CardSocket[i]), HasImage = ci != null }).OrderBy(i => i.CardSocket.CCDCardNumber).ThenBy(i => i.CardSocket.InnerSocketNumber).Select((r, i) => $"{(r.HasImage ? "1" : "0")}{(i % 8 == 7 ? " " : "")}")));

                        CheckIfAllSocketsGood(CurrentCycleCCD);

                        if (!Context.Configuration.HardwareSettings.RegisterEmptyImages)
                        {
                            for (int i = 0; i < Context.Configuration.HardwareSettings.SocketQuantity; i++)
                            {
                                if (!CurrentCycleCCD.IsSocketHasImage[i])
                                {
                                    CurrentCycleCCD.IsSocketGood[i] = true;
                                }
                            }
                        }

                        var IsSetBad = CurrentCycleCCD.IsSocketGood.Any(p => !p);
                        WorkingLog.Add(LoggerLevel.Critical, "Хорошие гнезда: " + System.String.Join("", CurrentCycleCCD.IsSocketGood.Select((ci, i) => $"{(ci ? 1 : 0)}{(i % 8 == 7 ? " " : "")}")));

                        Timings.CCDImagesProcessEnded = DateTime.Now;

                        //Проверить, работает ли бракер, если он был включен
                        RDPBResult = true;

                        if (RDPBIsStarted)
                        {
                            WorkingLog.Add(LoggerLevel.FullDetailedInformation, $"Работа с бракёром");

                            WorkingStep = WorkStep.RDPBSend;
                            WorkingStepTime[(int)WorkStep.RDPBSend] = sw.ElapsedTicks;

                            // сообщить бракеру о съеме
                            if (IsSetBad)
                            {
                                if (Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.SendBadCycleToRDPB)
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, "Съем: Плохой");

                                    new DoMCLib.Classes.Module.RDPB.Commands.SendSetIsBadCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync()
                                    .FireAndForgetWithResult(
                                            ProcessRDPBStatusGetWithBoxCreation
                                        ,
                                        (ex) =>
                                        {
                                            RDPBResult = false;
                                            WorkingLog.Add(LoggerLevel.Critical, "Ошибка бракера.", ex);

                                            WorkingLog.Add(LoggerLevel.Critical, "Остановка модуля бракера");
                                            new DoMCLib.Classes.Module.RDPB.Commands.RDPBStopCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync().FireAndForget();

                                        },
                                        UIContext
                                     );

                                }
                                else
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, "Съем: Плохой (но посылаем, что хороший)");
                                    new DoMCLib.Classes.Module.RDPB.Commands.SendSetIsOkCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync()
                                    .FireAndForgetWithResult(
                                            ProcessRDPBStatusGetWithBoxCreation
                                        ,
                                        (ex) =>
                                        {
                                            RDPBResult = false;
                                            WorkingLog.Add(LoggerLevel.Critical, "Ошибка бракера.", ex);

                                        },
                                        UIContext
                                     );

                                    /*try
                                    {
                                        MainController.CreateCommandInstance(typeof(RDPBModule.SendSetIsOkCommand)).ExecuteCommand();
                                    }
                                    catch
                                    {
                                        RDPBResult = false;
                                    }*/
                                }
                                RDPBCurrentStatus.CurrentBoxDefectCycles++;
                                RDPBCurrentStatus.TotalDefectCycles++;
                            }
                            else
                            {

                                new DoMCLib.Classes.Module.RDPB.Commands.SendSetIsOkCommand(Controller, Controller.GetModule(typeof(RDPBModule))).ExecuteCommandAsync()
                                  .FireAndForgetWithResult(
                                          ProcessRDPBStatusGetWithBoxCreation
                                      ,
                                      (ex) =>
                                      {
                                          RDPBResult = false;
                                          WorkingLog.Add(LoggerLevel.Critical, "Ошибка бракера.", ex);

                                      },
                                        UIContext
                                   );

                            }


                        }
                        else
                        {
                            WorkingLog.Add(LoggerLevel.FullDetailedInformation, $"Бракёр не включен");
                        }

                        CurrentCycleCCD.TransporterSide = RDPBCurrentStatus.CurrentTransporterSide;
                        WorkingStep = WorkStep.RecalcStandards;
                        WorkingStepTime[(int)WorkStep.RecalcStandards] = sw.ElapsedTicks;

                        Timings.CCDEtalonsRecalculateStarted = DateTime.Now;
                        WorkingLog.Add(LoggerLevel.Critical, "Перерасчет эталонов");
                        RecalcAllStandards(CurrentCycleCCD);

                        if ((DateTime.Now - lastSavedConfiguration).TotalSeconds > SaveTimeoutInSecodns)
                        {
                            WorkingStep = WorkStep.SaveConfiguration;
                            WorkingStepTime[(int)WorkStep.SaveConfiguration] = sw.ElapsedTicks;

                            WorkingLog.Add(LoggerLevel.Critical, "Сохранение текущей конфигурации");
                            var savetask = new Task(() =>
                            {
                                Context.Configuration.SaveFileProcessingDataSettings();
                            });
                            savetask.Start();
                            lastSavedConfiguration = DateTime.Now;
                        }
                        Timings.CCDEtalonsRecalculateEnded = DateTime.Now;

                        // запоминаем время завершения обработки изображений
                        //Timings.StopProcessImages = InterfaceDataExchange.PreciseTimer.ElapsedTicks;
                        //var ProcessDuration = InterfaceDataExchange.CCDDataEchangeStatuses.ProcessDuration * 1e-4;

                        //Если к этому моменту в очереди циклов больше 10 циклов, значит они не успевают сохраняться в базу данных или БД не работает
                        if (DBCyclesCCDLeftInQueue > MaxNumberOfCyclesInMemory / 2)
                        {
                            Errors.NotEnoughTimeToProcessSQL = true;
                        }
                        else
                        {
                            Errors.NotEnoughTimeToProcessSQL = false;
                        }

                        if (!Errors.NoLocalSQL && ((ActiveDevices & WorkingModule.LocalDB) == WorkingModule.LocalDB))
                        {
                            if (DBCyclesCCDLeftInQueue < MaxNumberOfCyclesInMemory)
                            {
                                try
                                {
                                    WorkingStep = WorkStep.SendToDB;
                                    WorkingStepTime[(int)WorkStep.SendToDB] = sw.ElapsedTicks;

                                    await new DoMCLib.Classes.Module.DB.Commands.EnqueueCycleDateCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync(CurrentCycleCCD);

                                    // ставим текущий цикл в общую очередь циклов для сохранения
                                    //MainController.CreateCommandInstance(typeof(DBModule.EnqueueCycleDateCommand)).ExecuteCommand(CurrentCycleCCD);

                                    WorkingLog.Add(LoggerLevel.Critical, $"Данные съема поставлены в очередь на запись. В очереди {DBCyclesCCDLeftInQueue} элемент(а,ов)");
                                }
                                catch (Exception ex)
                                {
                                    WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при постановке в очередь ({ex.Message}).");
                                    if (ActiveDevices.HasFlag(WorkingModule.LocalDB))
                                    {
                                        MessageBox.Show(ex.Message, "Ошибка передачи в БД", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                    }

                                }
                            }
                            else
                            {
                                WorkingLog.Add(LoggerLevel.Critical, $"Данные невозможно передать в БД. В очереди {DBCyclesCCDLeftInQueue} элемент(а,ов)");

                            }
                        }

                        var afterSync = LCBStatus.TimeOfLCBSynchrosignal; // Время получения сихроимпульса
                                                                          // Если был синхроимпульс пока мы обрабатывали, значит мы не успеваем и второй съем не читался вообще

                        if (afterSync != beforeSync && afterSync != DateTime.MinValue)
                        {
                            //выставляем ошибку, что мы не успеваем обрабатывать изображения
                            Errors.NotEnoughTimeToProcessData = true;
                            WorkingLog.Add(LoggerLevel.Critical, $"Был получен еще один синхросигнал. Время: {LCBStatus.TimeOfLCBSynchrosignal:dd-MM-yyyy HH\\:mm\\:ss.fff}");
                        }
                        else
                        {
                            Errors.NotEnoughTimeToProcessData = false;
                        }

                        //WorkingLog.Add("Эталоны 14: " + InterfaceDataExchange.SocketStandardExist());

                        //добавляем результаты проверки гнезд в список
                        Context.WorkingState.SocketStatuses?.Add(CurrentCycleCCD.TimeLCBSyncSignalGot, CurrentCycleCCD.IsSocketGood);
                        for (int i = 0; i < CurrentCycleCCD.IsSocketGood.Length; i++)
                            if (!CurrentCycleCCD.IsSocketGood[i])
                                Context.WorkingState.ErrorsBySockets[i]++;

                    }

                    //WorkingLog.Add("Эталоны 15: " + InterfaceDataExchange.SocketStandardExist());
                    if (Errors.MissedSyncrosignalCounter > 5)
                    {
                        if (!Errors.LCBDoesNotRespond)
                        {
                            Errors.LCBDoesNotSendSync = true;
                            ReconnectToLCB();
                            Errors.MissedSyncrosignalCounter = 0;
                        }
                    }
                    //WorkingLog.Add("Эталоны 16: " + InterfaceDataExchange.SocketStandardExist());
                    RDPBCurrentStatus.PreviousDirection = RDPBCurrentStatus.CurrentTransporterSide;

                    WorkingStep = WorkStep.ClearMemory;
                    WorkingStepTime[(int)WorkStep.ClearMemory] = sw.ElapsedTicks;

                    WorkingLog.Add(LoggerLevel.Critical, "Очистка неиспользуемой памяти");
                    GC.Collect();

                }
            }
            catch (ThreadAbortException taex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Работа принудительно остановлена. Сохранение текущей конфигурации");
                Context.Configuration.SaveFileProcessingDataSettings();
            }
            catch (Exception ex)
            {
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка при работе.", ex);
                Context.WorkingState.LastStopReason = StopReason.UnhandledException;
                return WorkingStatus.Error;
            }
            finally
            {
                // если была критическая ошибка, останавливаем работу
                WorkingStep = WorkStep.Stopped;
                WorkingStepTime[(int)WorkStep.Stopped] = sw.ElapsedTicks;
            }
            return WorkingStatus.Completed;
        }

        private void ProcessRDPBStatusGetWithBoxCreation(RDPBStatus newStatus)
        {
            RDPBCurrentStatus = newStatus;
            WorkingLog.Add(LoggerLevel.Critical, $"Получено от бракера {RDPBCurrentStatus.CommandType}. {RDPBCurrentStatus.ToString()}");

            if (!RDPBResult)
            {
                Errors.RemovingDefectedPreformsBlockError = true;
                WorkingLog.Add(LoggerLevel.Critical, "Ошибка бракера");
            }
            else
            {
                Errors.RemovingDefectedPreformsBlockError = false;
            }

            var boxdir = RDPBCurrentStatus.TransporterSide == RDPBTransporterSide.Left ? "Левый" : (
                RDPBCurrentStatus.TransporterSide == RDPBTransporterSide.Right ? "Правый" :
                (RDPBCurrentStatus.TransporterSide == RDPBTransporterSide.Stoped ? "Стоит" : "Ошибка"));
            WorkingLog.Add(LoggerLevel.Critical, "Короб: " + boxdir);

            RDPBCurrentStatus.CurrentTransporterSide = RDPBCurrentStatus.TransporterSide;

            if (RDPBCurrentStatus.PreviousDirection != RDPBTransporterSide.NotSet && RDPBCurrentStatus.PreviousDirection != RDPBCurrentStatus.CurrentTransporterSide)
            {
                var box = new DoMCLib.Classes.Box();
                box.BadCyclesCount = RDPBCurrentStatus.CurrentBoxDefectCycles;
                box.CompletedTime = DateTime.Now;
                box.TransporterSide = RDPBCurrentStatus.PreviousDirection;

                RDPBCurrentStatus.CurrentBoxDefectCycles = 0;
                WorkingLog.Add(LoggerLevel.Critical, "Смена короба");
                lastBoxRead = DateTime.MinValue;
                if (ActiveDevices.HasFlag(WorkingModule.LocalDB))
                {
                    WorkingLog.Add(LoggerLevel.Critical, "Создаем новый короб");
                    new DoMCLib.Classes.Module.DB.Commands.EnqueueBoxDateCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync(box)
                        .FireAndForgetWithResult(null, (ex) =>
                        {
                            WorkingLog.Add(LoggerLevel.Critical, "Не удалось создать короб в БД. ", ex);
                        });
                }
            }


            if (RDPBCurrentStatus.CoolingBlocksQuantity != Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.CoolingBlocksQuantity)
            {
                new DoMCLib.Classes.Module.RDPB.Commands.SetCoolingBlockQuantityCommand(Controller, Controller.GetModule(typeof(DBModule))).ExecuteCommandAsync(Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.CoolingBlocksQuantity)
                    .FireAndForgetWithResult(null, (ex) =>
                    {
                        WorkingLog.Add(LoggerLevel.Critical, $"Не удалось установить количество охраждающих блоков в бракёр. Конфигурация {Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.CoolingBlocksQuantity} блока не совпадает с бракёром {RDPBCurrentStatus.CoolingBlocksQuantity}.", ex);
                    });
                //MainController.CreateCommandInstance(typeof(RDPBModule.SetCoolingBlockQuantityCommand)).ExecuteCommand(Context.Configuration.HardwareSettings.RemoveDefectedPreformBlockConfig.CoolingBlocksQuantity);
            }
        }

        private void GetWorkModeStandard_Click(object sender, EventArgs e)
        {
            /*var ctrl = (Control)sender;
            var socketnumber = (int)ctrl.Tag;
            if (CurrentCycleCCD != null)
            {
                var sf = new DoMCInterface.ShowFrameForm();
                sf.Text = "Цикл: " + CurrentCycleCCD.CycleCCDDateTime.ToString() + " Номер гнезда: " + socketnumber;
                sf.Image = CurrentCycleCCD.Differences[socketnumber - 1];
                sf.Show();
            }*/
        }

        private void ResetTemporaryStatistics()
        {
            LCBStatus.TimeOfLCBSynchrosignal = DateTime.MinValue;
            LCBStatus.TimePreviousSyncSignalGot = DateTime.MinValue;
        }

        private void miLoadStandard_Click(object sender, EventArgs e)
        {

            var dir = System.IO.Path.Combine(Application.StartupPath, DoMCApplicationContext.StandardFolder);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            var od = new OpenFileDialog();
            od.Filter = "Эталоны (*.std)|*.std|Все файлы (*.*)|*.*";
            od.InitialDirectory = dir;
            od.DefaultExt = "std";
            od.AddExtension = true;
            if (od.ShowDialog() == DialogResult.OK)
            {
                Context.Configuration.LoadZIPStandardSettings(od.FileName);
                SetWindowStandardTitle(od.FileName);
            }
        }

        private async void timer1_Tick(object sender, EventArgs e)
        {
            var now = DateTime.Now;
            await GetArchiveDBModuleStatus();

            if (Context != null)
            {
                //если в этот съем еще не рисовали, то рисуем
                if (lastDrawCycleTime < LCBStatus.TimeOfLCBSynchrosignal)
                {
                    await CurrentDraw();
                    lastDrawCycleTime = LCBStatus.TimeOfLCBSynchrosignal;
                    if (LCBStatus.TimePreviousSyncSignalGot != null)
                    {
                        Context.WorkingState.CycleDuration = (LCBStatus.TimeOfLCBSynchrosignal - LCBStatus.TimePreviousSyncSignalGot.Value).TotalSeconds;
                        lblCycleDurationValue.Text = Context.WorkingState.CycleDuration.ToString("F1") + " с";
                    }
                    Context.WorkingState.CurrentBoxDefectCycles = RDPBCurrentStatus.CurrentBoxDefectCycles;
                    lblCurrentBoxDefectCycles.Text = RDPBCurrentStatus.CurrentBoxDefectCycles.ToString();
                }
                //if (IsWorkingModeStarted)
                {
                    if ((DateTime.Now - LCBStatus.TimeOfLCBSynchrosignal).TotalSeconds < 2)
                    {
                        pnlCurrentSockets.BackColor = Color.LightGreen;
                    }
                    else
                    {
                        pnlCurrentSockets.BackColor = this.BackColor;
                    }
                }
                Context.WorkingState.TotalDefectCycles = RDPBCurrentStatus.TotalDefectCycles;
                lblTotalDefectCycles.Text = Context.WorkingState.TotalDefectCycles.ToString();

                if (ArchiveDBModuleStatus.IsStarted && (now - lastBoxRead) > lastBoxReadTime)
                {
                    lastBoxRead = now;
                    var start = now.AddHours(-5);
                    try
                    {
                        var boxes = await new DoMCLib.Classes.Module.ArchiveDB.Commands.GetBoxFromCommand(Controller, Controller.GetModule(typeof(ArchiveDBModule))).ExecuteCommandAsync(start);
                        boxes = boxes.OrderBy(b => b.CompletedTime).ToList();
                        Context.WorkingState.Boxes = boxes;

                        lvBoxes.Items.Clear();
                        for (int i = 0; i < boxes.Count; i++)
                        {
                            var box = boxes[i];
                            var lvi = new ListViewItem(new string[] { box.CompletedTime.ToString("G"), box.BadCyclesCount.ToString(), box.TransporterSideToString() });
                            lvBoxes.Items.Add(lvi);
                        }
                        Errors.ArchiveModuleError = false;
                    }
                    catch (Exception ex)
                    {
                        WorkingLog.Add(LoggerLevel.Critical, "Ошибка при чтении списка выпущенных коробов", ex);
                        if (WorkingProcessController.IsRunning)
                        {
                            Errors.ArchiveModuleError = true;
                        }
                    }
                }
            }
            lblFooterStep.Text = $"Текущий шаг: {GetWorkStepText(WorkingStep)}";
            //если прошло больше 2 секунд после последней провеки ошибок, то показываем их
            if ((DateTime.Now - lastErrorCheck).TotalSeconds > 2)
            {
                lastErrorCheck = DateTime.Now;
                ShowCurrentErrors();
                ShowDevicesButtonStatuses();

            }
            // обновляем данные о нажатых/отжатых кнопках
            GetIsDevicesButtonWorking();

            if (RDPBCurrentStatus.IsTimeout && ActiveDevices.HasFlag(WorkingModule.RDPB))
            {
                WorkingLog.Add(LoggerLevel.Critical, "Бракер не ответил");
                DevicesErrors |= WorkingModule.RDPB;
            }
            else
            {
                DevicesErrors &= ~WorkingModule.RDPB;
            }
            if (ArchiveDBModuleStatus.IsStarted && (now - lastArchiveStatusRead) > lastArchiveStatusReadTime)
            {
                lastArchiveStatusRead = now;
            }
        }

        private async Task CurrentDraw()
        {
            pnlCurrentSockets.Invalidate();
            chCurrentLastHourSumBad.Series[0].Points.Clear();
            if (Context.WorkingState.SocketStatuses == null) return;
            var badPreformQuantity = Context.WorkingState.SocketStatuses.GetBadPreformsForSockets();
            for (int i = 0; i < badPreformQuantity.Length; i++)
            {
                chCurrentLastHourSumBad.Series[0].Points.AddXY(i + 1, badPreformQuantity[i]);
            }

            var maxbpq = badPreformQuantity.Max();
            var calulatedInterval = (maxbpq / 5 / 5) * 5;
            if (calulatedInterval == 0) calulatedInterval = maxbpq >= 5 ? maxbpq / 5 : 1;
            chCurrentLastHourSumBad.ChartAreas[0].AxisY.Interval = calulatedInterval;
            chCurrentLastHourSumBad.ChartAreas[0].AxisY.RoundAxisValues();
            await DrawAverageByCurrentSocket();
        }

        private async Task DrawAverageByCurrentSocket()
        {
            int socket = 0, period = 0;
            await this.InvokeAsync(() =>
            {
                socket = (int)nudAverageSocket.Value;
                period = (int)nudAveragePriod.Value;
            });
            await DrawAverageBySocket(socket, period);
        }

        private async Task DrawAverageBySocket(int socket, int period)
        {
            if (socket == 0 || period == 0) return;
            var values = await Context.WorkingState.GetAverageOfSocket(socket, period);
            var stdAverage = Context.WorkingState.AveragesOfStandards?[socket - 1];
            var limits = Context.Configuration.ReadingSocketsSettings.CCDSocketParameters[socket - 1]?.ImageCheckingParameters?.AveragePercentageLimits;

            if (chAverageOfSocketByTime.InvokeRequired)
                chAverageOfSocketByTime.Invoke(() => UpdatAverageChart(values, stdAverage, limits));
            else
                UpdatAverageChart(values, stdAverage, limits);

        }

        private void UpdatAverageChart(List<AverageOfSocket> values, short? stdAverage, AveragePercentageLimits? limits)
        {
            try
            {
                chAverageOfSocketByTime.Series.SuspendUpdates();

                chAverageOfSocketByTime.Series[0].Points.Clear();
                chAverageOfSocketByTime.Series[0].XValueType = ChartValueType.DateTime;
                short max = short.MinValue, min = short.MaxValue;

                var ordered = values.OrderBy(v => v.CycleTime).ToList();
                foreach (var value in ordered)
                {
                    var dpTotal = new DataPoint();
                    dpTotal.SetValueXY(value.CycleTime.ToOADate(), value.AveragesOfSocket);
                    dpTotal.Color = Color.Blue;
                    dpTotal.BorderWidth = 2;

                    chAverageOfSocketByTime.Series[0].Points.Add(dpTotal);
                    if (max < value.AveragesOfSocket) max = value.AveragesOfSocket;
                    if (min > value.AveragesOfSocket) min = value.AveragesOfSocket;
                }

                var visMinMax = DisplayAverageCalculationTools.GetMinMaxForGraph(min, max, stdAverage, (short?)limits?.DefectPercentage);

                chAverageOfSocketByTime.ChartAreas[0].AxisY.Maximum = visMinMax.max;
                chAverageOfSocketByTime.ChartAreas[0].AxisY.Minimum = visMinMax.min;

                if (limits != null && stdAverage != null)
                {
                    ChartTools.AddLimitsStripLines(chAverageOfSocketByTime, stdAverage.Value, new AveragePercentageLimits() { WarningPercentage = limits.WarningPercentage, DefectPercentage = limits.DefectPercentage });
                }
            }
            finally
            {
                chAverageOfSocketByTime.Series.ResumeUpdates();
            }
        }


        private async void nudAverageParameter_ValueChanged(object sender, EventArgs e)
        {
            await DrawAverageByCurrentSocket();
        }
        private void ShowCurrentErrors()
        {
            lbCurrentStatuses.Items.Clear();
            if (LCBStatus.TimeOfLCBSynchrosignal == DateTime.MinValue)
            {
                lbCurrentStatuses.Items.Add($"Время последнего синхросигнала: не получен");
            }
            else
                lbCurrentStatuses.Items.Add($"Время последнего синхросигнала: {LCBStatus.TimeOfLCBSynchrosignal:dd-MM-yyyy HH\\:mm\\:ss.fff}");
            lbCurrentStatuses.Items.Add($"В очереди базы данных {DBCyclesCCDLeftInQueue} из {MaxNumberOfCyclesInMemory} съемов");
            var errors = Errors.ActualErrors();
            Context.WorkingState.EquipmentErrors = errors;
            foreach (var p in errors)
            {
                lbCurrentStatuses.Items.Add(p);
            }
            if (!Context.WorkingState.IsRunning && Context.WorkingState.LastStopReason.HasValue)
            {
                lbCurrentStatuses.Items.Add($"Причина остановки: {Context.WorkingState.GetWorkingStatusString()}");
            }
            if (Context.WorkingState.IsRunning && Context.WorkingState.CCDCardsFails != null && (Errors.CCDNotRespond || Errors.NotEnoughTimeToGetCCD || Errors.CCDFrameNotReceived || Errors.CCDMemoryError))
            {
                lbCurrentStatuses.Items.Add($"Платы c ошибками: {string.Join(", ", Context.WorkingState.CCDCardsFails.Select(c => c + 1))}");
            }
            if (Context.WorkingState.IsRunning && Context.WorkingState.LEDCCDFails != null && Context.WorkingState.LEDCCDFails.Any())
            {
                lbCurrentStatuses.Items.Add($"Ошибки светодиодов: " +
                    $"{string.Join(", ", Context.WorkingState.LEDCCDFails.Select(f => f.LEDLine + 1))} " +
                    $"(Платы: {string.Join(", ", Context.WorkingState.LEDCCDFails.Select(f => f.CCDCard + 1))})");
            }
        }

        private void pnlCurrentSockets_Paint(object sender, PaintEventArgs e)
        {
            var goodsockets = Context.WorkingState.SocketStatuses?.GetLast() ?? new bool[96];// InterfaceDataExchange?.CurrentCycleCCD?.IsSocketGood ?? new bool[96];
            var socketsToSave = new bool[96];
            var IsSocketsChecking = Context.Configuration?.HardwareSettings?.SocketsToCheck ?? new bool[96];
            var bmp = VisualTools.DrawMatrix(pnlCurrentSockets.Size, goodsockets, socketsToSave, Context.WorkingState.ErrorsBySockets, IsSocketsChecking, Color.LawnGreen, Color.Red, Color.LightGray, Color.LimeGreen, pbCurrentShowStatistics.IsPressed);
            e.Graphics.DrawImage(bmp, 0, 0);

        }

        private void miResetStatistics_Click(object sender, EventArgs e)
        {
            Context.WorkingState.ResetStatistics();
            pnlCurrentSockets.Invalidate();
            //Statuses = new List<SocketStatus>();
        }

        private async void pbCurrentShowStatistics_Click(object sender, EventArgs e)
        {
            if (pbCurrentShowStatistics.IsPressed)
            {
                pbCurrentShowStatistics.Text = "Убрать статистику";
                pbCurrentShowStatistics.BackColor = Color.LimeGreen;
            }
            else
            {
                pbCurrentShowStatistics.Text = "Показать статистику";
                pbCurrentShowStatistics.BackColor = SystemColors.Control;

            }
            await CurrentDraw();
        }

        private async void pbDevices_Click(object sender, EventArgs e)
        {
            GetIsDevicesButtonWorking();
            if (WorkingProcessController.IsRunning)
            {
                if (ActiveDevices.HasFlag(WorkingModule.RDPB))
                {
                    if (!await StartRDPB())
                    {
                        UnPressDevice(WorkingModule.RDPB);
                        return;
                    }
                }
                else
                {
                    await StopRDPB();
                }
                if (ActiveDevices.HasFlag(WorkingModule.LocalDB))
                {
                    await StartDB();
                }
                else
                {
                    await StopDB();
                }
            }

        }

        private void UnPressDevice(WorkingModule wm)
        {
            DevicesFlagButtons[wm].IsPressed = false;
        }

        private async void DoMCWorkModeInterface_FormClosed(object sender, FormClosedEventArgs e)
        {

            try
            {
                await WorkingProcessController.StopAsync();
            }
            catch { }
            try
            {
                await StopArchiveDB();
            }
            catch { }

        }






        private void tabWorkAndArchive_DrawItem(object sender, DrawItemEventArgs e)
        {
            TabPage page = tabWorkAndArchive.TabPages[e.Index];
            Brush brush = new SolidBrush(page.BackColor);
            if (tabWorkAndArchive.SelectedTab == page)
                brush = new SolidBrush(Color.LawnGreen);
            e.Graphics.FillRectangle(brush, e.Bounds);

            Rectangle paddedBounds = e.Bounds;
            int yOffset = (e.State == DrawItemState.Selected) ? -2 : 1;
            paddedBounds.Offset(1, yOffset);
            TextRenderer.DrawText(e.Graphics, page.Text, e.Font, paddedBounds, page.ForeColor);
        }


        private void miRDPBLogs_Click(object sender, EventArgs e)
        {
            // FileAndDirectoryTools.OpenNotepad(Log.GetLogFileName(Log.LogModules.RDPB, Log.GetCurrentShiftDate()));

        }

        private void miDBLogs_Click(object sender, EventArgs e)
        {
            // FileAndDirectoryTools.OpenNotepad(Log.GetLogFileName(Log.LogModules.DB, Log.GetCurrentShiftDate()));

        }

        private void DoMCWorkModeInterface_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (MessageBox.Show("Вы уверены, что хотите выйти из программы ПМК", "", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                e.Cancel = true;
            }
        }

        private void miResetCounter_Click(object sender, EventArgs e)
        {
            Context.WorkingState.ResetTotalDefectCyles();
        }

        private async void miSettings_Click(object sender, EventArgs e)
        {

            try
            {
                if (!Context.IsInWorkingMode || MessageBox.Show("ПМК запущено. Вы уверены, что хотите закрыть окно рабочего режима?", "", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    try
                    {
                        await WorkingProcessController.StopAsync();
                    }
                    catch { }
                    var wmf = new DoMCSettingsInterface();
                    wmf.SetMainController(Controller, Context);
                    WorkingLog.Add(LoggerLevel.Critical, "Скрываем окно рабочего режима");
                    this.Hide();
                    WorkingLog.Add(LoggerLevel.Critical, "Показываем окно настроек");
                    try
                    {
                        wmf.ShowDialog();
                    }
                    catch { }
                    WorkingLog.Add(LoggerLevel.Critical, "Показываем окно рабочего режима");
                    this.Show();
                    WorkingLog.Add(LoggerLevel.Critical, "Начинаем применение настроек");
                    var loadingForm = new LoadingDataForm();
                    loadingForm.Show();
                    WorkingLog.Add(LoggerLevel.Critical, "Показываем окно ожидания");
                    Application.DoEvents();
                    WorkingLog.Add(LoggerLevel.Critical, "Применяем новые настройки");
                    try
                    {
                        if (UIContext != null)
                        {
                            var tcs = new TaskCompletionSource();
                            UIContext.Post(async _ =>
                            {
                                try
                                {
                                    await ChangeWorkingSettings();
                                    tcs.SetResult();
                                }
                                catch (Exception ex)
                                {
                                    tcs.SetException(ex);
                                }
                            }, null);
                            await tcs.Task; // дождёмся завершения
                        }
                        else
                            await ChangeWorkingSettings();
                    }
                    finally
                    {
                        WorkingLog.Add(LoggerLevel.Critical, "Применение настроек завершено");
                        loadingForm.Close();
                    }
                }
            }
            catch (Exception ex)
            {
                DoMCForms.Dialogs.DisplayMessage.Show(ex.Message + ex.StackTrace, "Ошибка");
            }

        }
        private async Task ChangeWorkingSettings()
        {
            WorkingLog.Add(LoggerLevel.Critical, "Изменение рабочих настроек");
            await SetSocketQuantity(Context?.Configuration.HardwareSettings.SocketQuantity ?? 96);
            await SetArchiveDBConfiguration();
            await CurrentDraw();
        }


        private void miCreateNewStandard_Click(object sender, EventArgs e)
        {

            if (WorkingProcessController.IsRunning)
            {
                MessageBox.Show("ПМК запущено. Для создания эталонов нужно остановить работу ПМК", "Создание эталонов");
                return;
            }
            var frm = new DoMCStandardCreateInterface(Controller, Context, WorkingLog);
            this.Enabled = false;
            try
            {
                frm.ShowDialog();
            }
            finally
            {
                this.Enabled = true;
            }
            SetWindowStandardTitle();

        }

        private void miSaveStandard_Click(object sender, EventArgs e)
        {

            var dir = System.IO.Path.Combine(Application.StartupPath, DoMCApplicationContext.StandardFolder);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            var sd = new SaveFileDialog();
            sd.InitialDirectory = dir;
            sd.DefaultExt = "std";
            sd.AddExtension = true;
            sd.Filter = "Эталоны (*.std)|*.std|Все файлы (*.*)|*.*";
            if (sd.ShowDialog() == DialogResult.OK)
            {
                Context.Configuration.SaveZIPStandardSettings(sd.FileName);
                SetWindowStandardTitle(sd.FileName);
            }

        }

        private void SetWindowStandardTitle(string standardName = null)
        {
            var title = "Рабочий режим ПМК";
            if (!string.IsNullOrEmpty(standardName))
            {
                title = $"{title}. Эталон: {standardName}";
            }
            Text = title;
        }

        private void DoMCWorkModeInterface_Resize(object sender, EventArgs e)
        {
            msWorkingModeMenu.Width = this.ClientSize.Width - 20;
        }

        private void miSocketsSettings_Click(object sender, EventArgs e)
        {

            var form = new DoMCLib.Forms.DoMCImageProcessSettingsListForm(Context);

            form.SocketParameters = Context.Configuration.ReadingSocketsSettings.CCDSocketParameters.CloneParameters();
            if (form.ShowDialog() == DialogResult.OK)
            {
                Context.Configuration.ReadingSocketsSettings.CCDSocketParameters = form.SocketParameters.CloneParameters();
                Context.Configuration.SaveFileReadingSocketsSettings();
                NotifyConfigurationUpdated();
            }

        }
        private void NotifyConfigurationUpdated()
        {
            if (Context != null && Context.Configuration != null && observer != null)
                observer.Notify(DoMCApplicationContext.ConfigurationUpdateEventName, Context.Configuration);
        }

        public DoMCApplicationContext GetContext()
        {
            return Context;
        }

        public void SetStandardForAllCurrentCCDSockets(CycleImagesCCD CurrentCycleCCD)
        {
            Parallel.For(0, CurrentCycleCCD.CurrentImages.Length, new ParallelOptions() { MaxDegreeOfParallelism = this.MaxDegreeOfParallelism }, i =>
            {
                try
                {
                    SetStandardForCurrentCCDSocket(CurrentCycleCCD, i);
                }
                catch (Exception ex)
                {
                    WorkingLog?.Add(LoggerLevel.Critical, $"Ошибка при установке эталона гнезда {i + 1}. ", ex);
                }
            });
        }
        public void CheckIfAllSocketsGood(CycleImagesCCD CurrentCycleCCD)
        {
            Errors.ImageProcessError = false;
            //for(int i=0; i<CurrentCycleCCD.CurrentImages.Length;i++)
            Parallel.For(0, CurrentCycleCCD.CurrentImages.Length, new ParallelOptions() { MaxDegreeOfParallelism = this.MaxDegreeOfParallelism }, i =>
            {
                try
                {
                    CheckIfSocketGood(CurrentCycleCCD, i);
                }
                catch (Exception ex)
                {
                    WorkingLog?.Add(LoggerLevel.Critical, $"Ошибка при проверке гнезда {i + 1}. ", ex);
                }
            });
        }
        public void CheckIfSocketGood(CycleImagesCCD CurrentCycleCCD, int EquipmentSocketNumber)
        {
            try
            {
                var LEDLineNumber = EquipmentSocketNumber / (Context.Configuration.HardwareSettings.SocketQuantity / 12);
                // нужно ли проверять это гнездо, есть ли в нем изображение и был ли включен светодиод в его линейке(или что-то сгорело)
                if (Context.Configuration.HardwareSettings.SocketsToCheck[EquipmentSocketNumber]
                    && CurrentCycleCCD.CurrentImages[EquipmentSocketNumber] != null
                    && (CurrentCycleCCD.LEDStatuses == null
                    || CurrentCycleCCD.LEDStatuses[LEDLineNumber])
                    )
                {
                    //есть ли конфигурация этого гнезда
                    if (Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[EquipmentSocketNumber].StandardImage != null)
                    {

                        var result = DoMCLib.Tools.ImageTools.CheckIfSocketGood(
                            CurrentCycleCCD.CurrentImages[EquipmentSocketNumber],
                            Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[EquipmentSocketNumber].StandardImage,
                            Context.Configuration.ReadingSocketsSettings.CCDSocketParameters[EquipmentSocketNumber].ImageCheckingParameters, new DoMCLib.LibLoggerAdditionalInfo() { SocketNumber = EquipmentSocketNumber + 1, IsWorkingMode = WorkingProcessController.IsRunning, AdditionalInfo = "" });

                        CurrentCycleCCD.Average = result.Average;
                        CurrentCycleCCD.IsSocketGood[EquipmentSocketNumber] = result.IsSocketGood;
                        CurrentCycleCCD.MaxDeviation = result.MaxDeviation;
                        CurrentCycleCCD.MaxDeviationPoint = result.MaxDeviationPoint;
                        CurrentCycleCCD.Differences[EquipmentSocketNumber] = result.ResultImage;
                        CurrentCycleCCD.SocketErrorType = result.SocketErrorType;
                        if (result.IsExceptionWhileCalculated)
                        {
                            WorkingLog.Add(LoggerLevel.Critical, $"Ошибка при принятии решения для гнезда {EquipmentSocketNumber}: {result.ExceptionMessage ?? ""}");
                            CurrentCycleCCD.IsSocketGood[EquipmentSocketNumber] = true;
                            Errors.ImageProcessError = true;
                        }


                    }
                }
                else
                {
                    // если нет, то гнездо автоматически считается хорошим
                    CurrentCycleCCD.IsSocketGood[EquipmentSocketNumber] = true;
                }
            }
            catch (Exception ex)
            {
                //Если что-то пошло не так, говорим, что ошибка и считаем гнездо хорошим
                this.Errors.ImageProcessError = true;
                WorkingLog.Add(LoggerLevel.Critical, $"Гнездо {EquipmentSocketNumber} не обработано из-за обшибки при обработке", ex);
                CurrentCycleCCD.IsSocketGood[EquipmentSocketNumber] = true;
            }
        }

        public short[] CheckIfSocketsHasImageAndGetAverage(CycleImagesCCD CurrentCycleCCD)
        {
            short[] avg = new short[CurrentCycleCCD.CurrentImages.Length];
            Parallel.For(0, CurrentCycleCCD.CurrentImages.Length, new ParallelOptions() { MaxDegreeOfParallelism = this.MaxDegreeOfParallelism }, i =>
            {
                avg[i] = CheckIfSocketHasImageAndGetAverage(CurrentCycleCCD, i);
            });
            return avg;
        }
        public short CheckIfSocketHasImageAndGetAverage(CycleImagesCCD CurrentCycleCCD, int EquipmentSocketNumber)
        {
            try
            {
                var LEDLineNumber = EquipmentSocketNumber / (Context.Configuration.HardwareSettings.SocketQuantity / 12);
                // нужно ли проверять это гнездо, есть ли в нем изображение и был ли включен светодиод в его линейке(или что-то сгорело)
                if (Context.Configuration.HardwareSettings.SocketsToCheck[EquipmentSocketNumber]
                    && CurrentCycleCCD.CurrentImages[EquipmentSocketNumber] != null
                    && (CurrentCycleCCD.LEDStatuses == null
                    || CurrentCycleCCD.LEDStatuses[LEDLineNumber]))
                {
                    var result = DoMCLib.Tools.ImageTools.Average(
                        CurrentCycleCCD.CurrentImages[EquipmentSocketNumber],
                        Context.Configuration.ReadingSocketsSettings.CCDSocketParameters[EquipmentSocketNumber].ImageCheckingParameters.GetRectangle());

                    CurrentCycleCCD.IsSocketHasImage[EquipmentSocketNumber] = result > Context.Configuration.HardwareSettings.AverageToHaveImage;
                    return result;
                }
                else
                {
                    // если нет, то гнездо автоматически считается хорошим
                    CurrentCycleCCD.IsSocketHasImage[EquipmentSocketNumber] = true;
                }
            }
            catch (Exception ex)
            {
                //Если что-то пошло не так, говорим, что ошибка и считаем гнездо хорошим
                this.Errors.ImageProcessError = true;
                CurrentCycleCCD.IsSocketHasImage[(EquipmentSocketNumber - 1)] = true;
            }
            return 0;

        }
        public void RecalcAllStandards(CycleImagesCCD CurrentCycleCCD)
        {
            Parallel.For(0, CurrentCycleCCD.CurrentImages.Length, new ParallelOptions() { MaxDegreeOfParallelism = this.MaxDegreeOfParallelism }, i =>
            {
                try
                {
                    if (CurrentCycleCCD.IsSocketHasImage[i])
                        RecalcStandard(CurrentCycleCCD, i);
                }
                catch (Exception ex)
                {
                    WorkingLog?.Add(LoggerLevel.Critical, $"Ошибка при перерасчете эталона гнезда {i + 1}. ", ex);
                }
            });
        }
        public void RecalcStandard(CycleImagesCCD CurrentCycleCCD, int EquipmentSocketNumber)
        {

            var LEDLineNumber = (EquipmentSocketNumber) / (Context.Configuration.HardwareSettings.SocketQuantity / 12);
            if (CurrentCycleCCD.IsSocketGood[EquipmentSocketNumber]
                && CurrentCycleCCD.LEDStatuses[LEDLineNumber])
            {
                var newStandard = ImageTools.GetNewStandard(
                    Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[EquipmentSocketNumber].StandardImage,
                    CurrentCycleCCD.CurrentImages[EquipmentSocketNumber],
                    Context.Configuration.HardwareSettings.StandardRecalculationParameters.Koefficient);
                if (newStandard != null)
                {
                    Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[EquipmentSocketNumber].StandardImage = newStandard;
                }
            }
        }
        public void SetStandardForCurrentCCDSocket(CycleImagesCCD CurrentCycleCCD, int EquipmentSocketNumber)
        {
            var newImg = ImageTools.ImageCopy(Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[EquipmentSocketNumber].StandardImage);
            CurrentCycleCCD.StandardImages[EquipmentSocketNumber] = newImg;
        }
        public async void ReconnectToLCB()
        {
            await new LCBStopCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();
            await new LCBStartCommand(Controller, Controller.GetModule(typeof(LCBModule))).ExecuteCommandAsync();

        }

        private void tsmiLogsArchive_Click(object sender, EventArgs e)
        {
            var dir = WorkingLog.GetBasePath();
            FileAndDirectoryTools.OpenFolder(dir);
        }

        private void DoMCNotFoundErrorMessage()
        {
            MessageBox.Show("Не найдено устройство управления платами ПМК", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            this.Close();
        }
        private void DoMCNoConfigurationErrorMessage()
        {
            MessageBox.Show("Не закончено конфигурирование системы", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCNotAbleLoadConfigurationErrorMessage()
        {
            MessageBox.Show("Не могу загрузить конфигурацию в плату", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCNotAbleToReadSocketErrorMessage()
        {
            MessageBox.Show("Не удалось прочитать гнездо", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCSocketIsNotConfiguredErrorMessage()
        {
            MessageBox.Show("Гнездо не сконфигурировано", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCConfigurationNotLoadedErrorMessage()
        {
            MessageBox.Show("Конфигурация не загружена в плату", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCNotInitializedErrorMessage()
        {
            MessageBox.Show("Плата не инициализирована", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        private void DoMCNetworkCardNotSelectedErrorMessage()
        {
            MessageBox.Show("Не выбрана сетевая плата", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        private string GetWorkStepText(WorkStep step)
        {
            switch (step)
            {
                case WorkStep.Stopped: return "Остановлен";
                case WorkStep.Prepare: return "Подготовка";
                case WorkStep.WaitForSyncroSignal: return "Ожидание синхросигнала";
                case WorkStep.ReadingSocketsCompleted: return "Завершено чтение гнезд";
                case WorkStep.StartReadingImages: return "Начало получения данных";
                case WorkStep.ReadingImagesCompleted: return "Завершено получение данных";
                case WorkStep.SearchForDefectedPreforms: return "Поиск дефектов";
                case WorkStep.RDPBSend: return "Отправка данных в бракёр";
                case WorkStep.SendToDB: return "Отправка в базу данных";
                case WorkStep.RecalcStandards: return "Перерасчет эталонов";
                case WorkStep.SaveConfiguration: return "Сохранение конфигурации";
                case WorkStep.ClearMemory: return "Очистка памяти";
                default: return "Неизвестно";
            }
        }

        private void btnTest_Click(object sender, EventArgs e)
        {
            Errors.ImageProcessError = false;

            var oldStd = new short[96][,];
            var oldCheckSockets = new bool[96];
            Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage = new SocketStandardsImage[96];
            if (Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage != null)
            {
                for (int i = 0; i < Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage.Length; i++)
                {
                    oldStd[i] = Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[i]?.StandardImage ?? null;
                    oldCheckSockets[i] = Context.Configuration.HardwareSettings.SocketsToCheck[i];
                }
            }
            for (int i = 0; i < Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage.Length; i++)
            {
                Context.Configuration.HardwareSettings.SocketsToCheck[i] = true;
            }

            var CurrentCycleCCD = new CycleImagesCCD();
            CurrentCycleCCD.CurrentImages = new short[96][,];
            CurrentCycleCCD.Differences = new short[96][,];
            CurrentCycleCCD.IsSocketGood = new bool[96];
            CurrentCycleCCD.LEDStatuses = Enumerable.Range(0, 12).Select(i => true).ToArray();
            var rnd = new Random(0);
            for (int i = 0; i < CurrentCycleCCD.CurrentImages.Length; i++)
            {
                var diffPercent = 10d;
                var img = new short[512, 512];
                long sum = 0;
                for (int x = 0; x < 512; x++)
                {
                    for (int y = 0; y < 512; y++)
                    {
                        var v = (short)rnd.Next(200, short.MaxValue / 2);
                        img[y, x] = v;
                        sum += v;

                    }
                }
                CurrentCycleCCD.CurrentImages[i] = img;

                var avg = sum / 262144;
                var diff = avg * diffPercent / 100;
                var std = new short[512, 512];
                for (int x = 0; x < 512; x++)
                {
                    for (int y = 0; y < 512; y++)
                    {
                        std[y, x] = (short)(img[y, x] - diff);

                    }
                }
                Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[i] = new SocketStandardsImage();
                Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[i].StandardImage = std;
            }

            //CheckIfAllSocketsGood(CurrentCycleCCD);

            for (int i = 0; i < 96; i++)
            {
                CheckIfSocketGood(CurrentCycleCCD, i);
            }

            for (int i = 0; i < Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage.Length; i++)
            {
                Context.Configuration.ProcessingDataSettings.CCDSocketStandardsImage[i].StandardImage = oldStd[i];
                Context.Configuration.HardwareSettings.SocketsToCheck[i] = oldCheckSockets[i];
            }
        }

        private void DoMCWorkModeInterface_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.Alt && e.Control && e.KeyCode == Keys.F12)
            {
                pnlTest.Visible = !pnlTest.Visible;
            }
        }
    }


    public class DisplayCycleData
    {
        public bool IsRemote;
        public CycleData CycleData;
    }

    public class CycleTag
    {
        public int CycleID;
        public bool IsRemote;
        public CycleTag(int cycleID, bool isRemote)
        {
            CycleID = cycleID;
            IsRemote = isRemote;
        }
    }

    public enum WorkStep
    {
        Stopped = 0,
        Prepare = 1,
        WaitForSyncroSignal = 2,
        ReadingSocketsCompleted = 3,
        StartReadingImages = 4,
        ReadingImagesCompleted = 5,
        SearchForDefectedPreforms = 6,
        RDPBSend = 7,
        SendToDB = 8,
        RecalcStandards = 9,
        SaveConfiguration = 10,
        ClearMemory = 11
    }

    public class ButtonsPresses
    {
        public PressButton Button;
        public bool ButtonPressed;
    }
    public class Timings
    {
        public DateTime CCDStart;
        public DateTime CCDEnd;
        public DateTime CCDGetImagesStarted;
        public DateTime CCDGetImagesEnded;
        public DateTime CCDImagesProcessStarted;
        public DateTime CCDImagesProcessEnded;
        public DateTime CCDEtalonsRecalculateStarted;
        public DateTime CCDEtalonsRecalculateEnded;

        public long ImageProcessStart;

    }

    public class LCBStatus
    {
        public bool[] LEDStatus = new bool[12];
        public DateTime? TimePreviousSyncSignalGot;
        public DateTime TimeOfLCBSynchrosignal;
        public DateTime TimeSyncSignalGotForShowInCycle;
        public DateTime LastLedStatusesGotTime;
        public bool IsRunning = false;
    }

    public class ArchiveDBModuleStatus
    {
        public bool IsStarted;
        public DateTime LastErrorTime;
        public Exception LastError;
    }

}
