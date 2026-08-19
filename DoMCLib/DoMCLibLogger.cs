using DoMCModuleControl.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DoMCLib
{
    public static class DoMCLibLogger
    {
        public static ILogger Logger { get; private set; }
        public static void GetLoggerFromController(DoMCModuleControl.MainController controller)
        {
            Logger = controller.GetLogger("Debug");
        }

        /// <summary>
        /// Записать сообщение в лог
        /// </summary>
        /// <param name="level">Тип сообщения</param>
        /// <param name="Message">Сообщение</param>
        public static void Add(LoggerLevel level, string Message)
        {
            if (Logger != null)
            {
                Logger.Add(level, Message);
            }
        }
        /// <summary>
        /// Записать исключение с сообщением в лог
        /// </summary>
        /// <param name="level">Тип сообщения</param>
        /// <param name="Message">Сообщение</param>
        /// <param name="exception">Исключение</param>
        public static void Add(LoggerLevel level, string Message, Exception exception)
        {
            if (Logger != null)
            {
                Logger.Add(level, Message, exception);
            }
        }
    }
    public class LibLoggerAdditionalInfo
    {
        public int SocketNumber;
        public int DecisionIndex;
        public bool IsWorkingMode;
        public string AdditionalInfo;
    }
}
