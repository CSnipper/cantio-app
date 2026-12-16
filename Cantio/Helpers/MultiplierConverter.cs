using System.Globalization;
using System.Windows.Data;
using Cantio.Services;

namespace Cantio.Helpers;

/// <summary>Pole mnożnika (interlinia): pokazuje „×1.35", a wpisane „1,5" / „1.5" / „×1.5" czyta tak samo.</summary>
public class MultiplierConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d ? MultiplierText.Format(d) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => MultiplierText.TryParse(value as string, out var d) ? d : System.Windows.Data.Binding.DoNothing;
}
