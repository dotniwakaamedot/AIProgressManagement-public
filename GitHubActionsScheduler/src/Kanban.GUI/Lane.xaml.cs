using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;

namespace Kanban.GUI;

public partial class Lane : UserControl
{
    public string Column { get; }

    public Lane(string column, string title, string color)
    {
        InitializeComponent();
        Column = column;
        Heading.Text = title;
        Dot.Fill = (Brush)new BrushConverter().ConvertFromString(color)!;
        AutomationProperties.SetName(Cards, title);
    }
}
