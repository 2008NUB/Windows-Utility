using System.Globalization;
using System.Windows.Data;
using CloudFileRefresher.Core.Processing;

namespace CloudFileRefresher;

/// <summary>Short status text for the Status column.</summary>
public sealed class StageToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        FileStage.Pending => "",
        FileStage.Queued => "Queued",
        FileStage.Checking => "Checking",
        FileStage.FreeingUpSpace => "Freeing up space",
        FileStage.OnlineOnly => "Online-only",
        FileStage.Downloading => "Downloading",
        FileStage.Done => "Done",
        FileStage.Skipped => "Skipped",
        FileStage.Failed => "Failed",
        FileStage.Canceled => "Canceled",
        _ => value?.ToString() ?? "",
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
