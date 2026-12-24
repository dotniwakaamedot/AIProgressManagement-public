using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Kanban.GUI;

public partial class OrderGraph : UserControl
{
    private const double NodeWidth = 236, NodeHeight = 116, Gap = 72, Row = NodeHeight + 14;
    private readonly List<(int From, int To, Path Arrow)> edges = [];
    internal event Action<IssueCard>? Selected;

    public OrderGraph() => InitializeComponent();

    private void ZoomIn(object sender, RoutedEventArgs e) => SetScale(Scale.ScaleX + .1);
    private void ZoomOut(object sender, RoutedEventArgs e) => SetScale(Scale.ScaleX - .1);
    private void ResetZoom(object sender, RoutedEventArgs e) => SetScale(1);

    private void SetScale(double scale)
    {
        Scale.ScaleX = Scale.ScaleY = Math.Clamp(scale, .4, 1.5);
        Zoom.Content = $"{Scale.ScaleX * 100:0}%";
    }

    internal void Render(IReadOnlyList<IssueCard> cards, int? selected, bool stale)
    {
        Surface.Children.Clear();
        edges.Clear();
        var nodes = stale ? [] : ExecutionPlan.Build(cards);
        Diagram.Visibility = nodes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Message.Text = stale ? "最新の情報を取得できるまで、おすすめ実行順は表示しません。" :
            nodes.Count == 0 ? "未完了の Issue はありません。" : "";
        if (nodes.Count == 0) return;

        Heading.Text = $"未完了 {nodes.Count} 件　·　おすすめ順 {nodes.Count(n => n.Rank != null)} 件";
        var positions = new Dictionary<int, Point>();
        var groups = nodes.GroupBy(n => n.Stage).ToArray();
        Surface.Width = groups.Length * (NodeWidth + Gap);
        Surface.Height = 56 + groups.Max(g => g.Count()) * Row;
        for (int column = 0; column < groups.Length; column++)
        {
            var group = groups[column];
            double x = 4 + column * (NodeWidth + Gap);
            string label = group.First().Warning == null ? $"段階 {group.Key}" : "順序未定";
            var heading = new TextBlock
            {
                Text = $"{label}　·　{group.Count()} 件",
                FontWeight = FontWeights.SemiBold
            };
            Place(heading, x, 8);
            double y = 56;
            foreach (var node in group)
            {
                var button = new RadioButton
                {
                    Width = NodeWidth, Height = NodeHeight, DataContext = node,
                    Style = (Style)Resources["Node"], IsChecked = node.Card.Number == selected
                };
                button.Checked += (_, _) =>
                {
                    Highlight(node.Card.Number);
                    Selected?.Invoke(node.Card);
                };
                Place(button, x, y);
                positions.Add(node.Card.Number, new Point(x, y + NodeHeight / 2));
                y += Row;
            }
        }
        foreach (var node in nodes)
        {
            foreach (int from in node.Card.BlockedBy.Distinct())
            {
                if (!positions.TryGetValue(from, out var start)) continue;
                var arrow = Arrow(start, positions[node.Card.Number]);
                Surface.Children.Add(arrow);
                edges.Add((from, node.Card.Number, arrow));
            }
        }
        Highlight(selected);
    }

    private void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        Surface.Children.Add(element);
    }

    private void Highlight(int? number)
    {
        foreach (var (from, to, arrow) in edges)
        {
            bool active = number == from || number == to;
            arrow.Stroke = active ? (Brush)Resources["Accent"] : Brushes.SlateGray;
            arrow.StrokeThickness = active ? 3 : 1.6;
            Panel.SetZIndex(arrow, active ? 1 : 0);
        }
    }

    private static Path Arrow(Point source, Point target)
    {
        var geometry = new StreamGeometry();
        using (var line = geometry.Open())
        {
            bool sameColumn = source.X == target.X;
            var start = new Point(source.X + NodeWidth, source.Y);
            var end = sameColumn ? new Point(target.X + NodeWidth, target.Y + 23) : target;
            line.BeginFigure(start, false, false);
            if (sameColumn)
            {
                // Unresolved edges share the right margin, including self-dependencies.
                line.LineTo(new(start.X + 36, start.Y), true, false);
                line.LineTo(new(start.X + 36, end.Y), true, false);
            }
            else if (end.X - start.X > Gap)
            {
                // Skip intermediate columns through the gutter above the first row.
                line.LineTo(new(start.X + 20, start.Y), true, false);
                line.LineTo(new(start.X + 20, 42), true, false);
                line.LineTo(new(end.X - 20, 42), true, false);
                line.LineTo(new(end.X - 20, end.Y), true, false);
            }
            else
            {
                line.BezierTo(new(start.X + 38, start.Y), new(end.X - 38, end.Y),
                    new(end.X - 10, end.Y), true, false);
            }
            line.LineTo(end, true, false);
            double back = sameColumn ? 8 : -8;
            line.BeginFigure(new(end.X + back, end.Y - 5), false, false);
            line.LineTo(end, true, false);
            line.LineTo(new(end.X + back, end.Y + 5), true, false);
        }
        geometry.Freeze();
        return new Path { Data = geometry, IsHitTestVisible = false };
    }
}
