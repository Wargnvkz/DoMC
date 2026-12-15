using DoMCLib.Classes.Module.ArchiveDB;
using DoMCModuleControl;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;

namespace DoMCLib.Classes.Module.API.Controllers
{
    [Route("api/[controller]")] // Маршрут: /api/status
    [ApiController] // Упрощает обработку APIModule (валидация, JSON)
    public class StatusController : ControllerBase
    {

        private readonly Func<DoMCApplicationContext> _getContext;
        private readonly Func<IMainController> _getController;

        public StatusController(Func<DoMCApplicationContext> getContext, Func<IMainController> getController)
        {
            _getContext = getContext;
            _getController = getController;
        }

        [HttpGet] // GET /api/status
        public async Task<IActionResult> Get()
        {
            var context = _getContext();
            var response = new APIStatusResponse()
            {
                WorkingState = context.WorkingState,
                LastDefects = await context.WorkingState.GetDefectesCycles(_getController(), 12),
                Boxes = await context.WorkingState.GetBoxes(_getController(), 12)
            };
            return Ok(response);
        }

        [HttpPost("reset-statistics")] // POST /api/status
        public IActionResult ResetStatistics()
        {
            var context = _getContext();
            context.WorkingState.ResetStatistics();
            return Ok();
        }

        [HttpPost("reset-cycles")] // POST /api/status
        public IActionResult ResetCycles()
        {
            var context = _getContext();
            context.WorkingState.ResetTotalDefectCyles();

            return Ok();
        }


        // мониторинг для zabix
        [HttpGet("monitoring")] // GET /api/status/monitoring
        public IActionResult GetMonitoring()
        {
            var ws = _getContext().WorkingState;
            var errors = ws.EquipmentErrors?.ToArray() ?? Array.Empty<string>();

            var state = GetState(ws);

            return Ok(new
            {
                stateCode = (int)state,
                state = state.ToString(),
                stopReason = ws.LastStopReason?.ToString(),
                errorText = string.Join("; ", errors),
                cycleDuration = ws.CycleDuration,
                totalDefectCycles = ws.TotalDefectCycles,
                boxDefectCycles = ws.CurrentBoxDefectCycles,
                ccdFails = ws.CCDCardsFails?.Count ?? 0,
                ledFails = ws.LEDCCDFails?.Count ?? 0
            });
        }
        private static PmkState GetState(WorkingState ws)
        {
            if (ws.IsRunning)
            {
                bool hasErrors = ws.EquipmentErrors?.Count > 0
                              || ws.CCDCardsFails?.Count > 0
                              || ws.LEDCCDFails?.Count > 0;

                return hasErrors ? PmkState.WorkingWithErrors : PmkState.Working;
            }

            return ws.LastStopReason switch
            {
                null or StopReason.Manual => PmkState.Stopped,
                _ => PmkState.Failed
            };
        }
        public enum PmkState
        {
            Stopped = 0,           // стоит: после запуска или остановлена вручную
            Working = 1,           // работает
            WorkingWithErrors = 2, // работает, но есть ошибки
            Failed = 3             // остановилась из-за ошибки
        }
    }

    [Route("api/[controller]")] // Маршрут: /api/control
    [ApiController] // Упрощает обработку APIModule (валидация, JSON)
    public class WorkingController : ControllerBase
    {

        private readonly Func<DoMCApplicationContext> _getContext;
        private readonly Func<IMainController> _getController;

        public WorkingController(Func<DoMCApplicationContext> getContext, Func<IMainController> getController)
        {
            _getContext = getContext;
            _getController = getController;
        }

        [HttpPost("start")] // POST /api/control
        public IActionResult Start()
        {
            var context = _getContext();
            context.WorkingState.StartWork();
            return Ok();
        }

        [HttpPost("stop")] // POST /api/control
        public IActionResult Stop()
        {
            var context = _getContext();
            context.WorkingState.StartWork();
            return Ok();
        }

    }
    [Route("api/[controller]")] // Маршрут: /api/control
    [ApiController] // Упрощает обработку APIModule (валидация, JSON)
    public class SocketsController : ControllerBase
    {

        private readonly Func<DoMCApplicationContext> _getContext;
        private readonly Func<IMainController> _getController;

        public SocketsController(Func<DoMCApplicationContext> getContext, Func<IMainController> getController)
        {
            _getContext = getContext;
            _getController = getController;
        }

        [HttpGet] // POST /api/control
        public async Task<IActionResult> Get([FromQuery] int socket, [FromQuery] int period)
        {
            var context = _getContext();
            if (context == null) return Empty;
            var values = await context.WorkingState.GetAverageOfSocket(socket, period);
            var limits = context.Configuration.ReadingSocketsSettings?.CCDSocketParameters[socket - 1]?.ImageCheckingParameters?.AveragePercentageLimits;
            var stdAverage = context.WorkingState?.AveragesOfStandards[socket - 1];
            return Ok(new SocketAverageData()
            {
                Averages = values,
                StandardAverage = stdAverage,
                Limits = limits
            });
        }
    }

    public class APIStatusResponse
    {
        public WorkingState WorkingState;
        public List<DefectedCycleSockets> LastDefects;
        public List<Box> Boxes;
    }
    public class SocketAverageData
    {
        public List<AverageOfSocket>? Averages { get; set; }
        public short? StandardAverage { get; set; }
        public AveragePercentageLimits? Limits { get; set; }
    }
}
