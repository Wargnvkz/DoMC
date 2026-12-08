using DoMCLib.Classes.Configuration.CCD;
using DoMCLib.Configuration;
using DoMCLib.Tools;
using System.Drawing;
using System.Runtime.Serialization;

namespace DoMCLib.Classes
{
    [DataContract]
    public class MakeDecision
    {
        [DataMember]
        public List<DecisionOperation> Operations = new List<DecisionOperation>();
        [DataMember]
        public MakeDecisionAction DecisionAction;
        [DataMember]
        public DecisionActionResult Result;
        [DataMember]
        public short ParameterCompareGoodIfLess;

        public bool IsMakeDecisionSet()
        {
            return Operations.Count > 0;
        }

        public void AddNextOperation(DecisionOperation operation)
        {
            Operations.Add(operation);
        }
        public void InsertOperation(int index, DecisionOperation operation)
        {
            Operations.Insert(index, operation);
        }
        public DecisionOperation GetOperation(int index)
        {
            return Operations[index];
        }
        public void RemoveOperation(int index)
        {
            Operations.RemoveAt(index);
        }
        public bool IsImageGood(short[,] std, short[,] img, ImageProcessParameters ipp, out short[,] ResultImg, out Point? MaxCoord, LibLoggerAdditionalInfo logInfo = null)
        {
            var srcImgAvg = ImageTools.Average(img, ipp.GetRectangle());
            short[][,] res;
            if (Operations != null)
            {
                res = new short[][,] { std, img };
                foreach (var op in Operations)
                {
                    res = op.Operation(ipp, res);
                }
            }
            else
            {
                var op = new DecisionOperation() { OperationType = DecisionOperationType.Difference };
                res = new short[][,] { std, img };
                res = op.Operation(ipp, res);
            }
            // прсле Difference res[0]-difference, res[1]-std
            ResultImg = res[0];
            MaxCoord = null;
            switch (DecisionAction)
            {
                case MakeDecisionAction.Average:
                    var avg = ImageTools.Average(res[0], ipp.GetRectangle());
                    DoMCLibLogger.Add(DoMCModuleControl.Logging.LoggerLevel.FullDetailedInformation, "Принятие решения (среднее). " + (logInfo != null ? $"Режим работы: {logInfo.IsWorkingMode}, Гнездо: {logInfo.SocketNumber}, Решение N: {logInfo.DecisionIndex}, Дополнительная информация: {logInfo.AdditionalInfo}" : "") + $"Среднее изображения: {avg}, Порог: {ParameterCompareGoodIfLess}");
                    return avg < ParameterCompareGoodIfLess;
                case MakeDecisionAction.AverageInPercent:
                    var avgImg = ImageTools.Average(res[0], ipp.GetRectangle());
                    if (std == null) throw new Exception("Нет изображение эталона");
                    var avgStd = ImageTools.Average(res[1], ipp.GetRectangle());
                    if (avgStd == 0) avgStd++;
                    var RelDiff = Math.Abs(avgImg * 100d / avgStd);
                    DoMCLibLogger.Add(DoMCModuleControl.Logging.LoggerLevel.FullDetailedInformation, "Принятие решения (среднее в %). " + (logInfo != null ? $"Режим работы: {logInfo.IsWorkingMode}, Гнездо: {logInfo.SocketNumber}, Решение N: {logInfo.DecisionIndex}, Дополнительная информация: {logInfo.AdditionalInfo}" : "") + $"Среднее эталона: {avgStd}, Среднее исходного изображения: {srcImgAvg}, Среднее конечного изображения после обработки: {avgImg}, Относительная разница: {RelDiff}%, Порог: {ParameterCompareGoodIfLess}");

                    return RelDiff < ParameterCompareGoodIfLess;
                case MakeDecisionAction.Max:
                    var resultImage = ImageTools.ClearOutsideRect(res[0], ipp.GetRectangle());
                    ResultImg = resultImage;
                    var imgarr = resultImage.Cast<short>().ToArray();
                    var max = Math.Max(Math.Abs(imgarr.Max()), Math.Abs(imgarr.Min()));
                    var index = Array.FindIndex<short>(imgarr, e => Math.Abs(e) == max);
                    MaxCoord = new Point(index % 512, index / 512);
                    DoMCLibLogger.Add(DoMCModuleControl.Logging.LoggerLevel.FullDetailedInformation, "Принятие решения (максимум). " + (logInfo != null ? $"Режим работы: {logInfo.IsWorkingMode}, Гнездо: {logInfo.SocketNumber}, Решение N: {logInfo.DecisionIndex}, Дополнительная информация: {logInfo.AdditionalInfo}" : "") + $"Максимальное значение изображения: {max}, Порог: {ParameterCompareGoodIfLess}");
                    return max < ParameterCompareGoodIfLess;
                default: return true;
            }
        }

        public static List<Tuple<DecisionOperationType, string>> GetDecisionOperationTypeList()
        {
            return new List<Tuple<DecisionOperationType, string>>()
            {
                new Tuple<DecisionOperationType, string>(DecisionOperationType.None,"-"),
                new Tuple<DecisionOperationType, string>(DecisionOperationType.Normalize,"Нормализация"),
                new Tuple<DecisionOperationType, string>(DecisionOperationType.Difference,"Разница"),
                new Tuple<DecisionOperationType, string>(DecisionOperationType.Dispersion,"Дисперсия")
            };
        }
        public static List<Tuple<MakeDecisionAction, string>> GetMakeDecisionActionList()
        {
            return new List<Tuple<MakeDecisionAction, string>>()
            {
                new Tuple<MakeDecisionAction, string>(MakeDecisionAction.Average,"Среднее"),
                new Tuple<MakeDecisionAction, string>(MakeDecisionAction.Max,"Максимум"),
                new Tuple<MakeDecisionAction, string>(MakeDecisionAction.AverageInPercent,"Среднее %"),
            };
        }

        public MakeDecision Clone()
        {
            var md = new MakeDecision();
            md.DecisionAction = DecisionAction;
            md.Result = Result;
            md.ParameterCompareGoodIfLess = ParameterCompareGoodIfLess;
            md.Operations = new List<DecisionOperation>();
            md.Operations.AddRange(Operations.Select(o => o.Clone()));
            return md;
        }
    }
}
