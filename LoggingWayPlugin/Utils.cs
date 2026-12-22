using Lumina.Excel.Sheets;

namespace LoggingWayPlugin
{
    public static class Utils
    {
        public static string GetCurrentZoneName()
        {
            var territory = Service.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(Service.ClientState.TerritoryType);
            var name = territory?.PlaceName.ValueNullable?.Name.ExtractText();
            return string.IsNullOrEmpty(name) ? "Unknown" : name;
        }
    }
}
