using Microsoft.UI.Xaml.Data;

namespace WSLCC.App.Converters;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool flag ? !flag : true;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is bool flag ? !flag : true;
}
