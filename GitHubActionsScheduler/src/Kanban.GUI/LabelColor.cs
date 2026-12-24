using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Kanban.GUI;

public sealed class LabelColor : IValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture)
    {
        if (value is not string { Length: 6 } hex || !hex.All(char.IsAsciiHexDigit)) return Brushes.Gray;
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
    }

    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
