using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class ExecutionPlanPane : UserControl
{
    private const double MarginSize = 14;
    private const double CardWidth = 176;
    private const double ColumnSpacing = 45;
    private const double RowSpacing = 16;
    private readonly ExecutionPlan _plan;
    private double CardHeight => _plan.IsActual ? 92 : 72;
    internal ExecutionPlan Plan => _plan;
    private Border? _selectedCard;

    internal ExecutionPlanPane(ExecutionPlan plan)
    {
        _plan = plan;
        InitializeComponent();
        RawTab.Header = "_" + plan.Format;
        string kind = plan.IsActual ? "Actual plan" : "Estimated plan";
        PlanStatus.Text = PlanDisplay.Join(kind, plan.GraphLimited ? "First 200 operators shown" : "Data flows right to left", plan.Note);
        if (plan.Root is null)
        {
            PlanViews.SelectedItem = RawTab;
            return;
        }

        DrawGraph(plan.Root);
    }

    private void DrawGraph(PlanOperator root)
    {
        var placements = new List<Placement>();
        var connections = new List<(Point Input, Point Output)>();
        double nextRow = MarginSize;
        Place(root, 0);
        Graph.Width = placements.Max(item => item.Location.X) + CardWidth + MarginSize;
        Graph.Height = nextRow - RowSpacing + MarginSize;
        foreach (var (input, output) in connections)
        {
            DrawConnection(input, output);
        }

        foreach (var placement in placements)
        {
            var card = AddCard(placement);
            if (ReferenceEquals(placement.Operator, root))
            {
                SelectOperator(placement.Operator, card);
            }
        }

        Point Place(PlanOperator operation, int depth)
        {
            var children = operation.Children.Select(child => Place(child, depth + 1)).ToArray();
            double y;
            if (children.Length == 0)
            {
                y = nextRow;
                nextRow += CardHeight + RowSpacing;
            }
            else
            {
                y = (children[0].Y + children[^1].Y) / 2;
            }
            var position = new Point(MarginSize + depth * (CardWidth + ColumnSpacing), y);
            placements.Add(new Placement(operation, position));
            foreach (var child in children)
            {
                connections.Add((new Point(child.X, child.Y + CardHeight / 2),
                    new Point(position.X + CardWidth, position.Y + CardHeight / 2)));
            }
            return position;
        }
    }

    private void DrawConnection(Point input, Point output)
    {
        double center = (input.X + output.X) / 2;
        var line = new Polyline
        {
            Points = [input, new Point(center, input.Y), new Point(center, output.Y), output],
            StrokeThickness = 1.2,
            IsHitTestVisible = false
        };
        line.SetResourceReference(Shape.StrokeProperty, "SecondaryInk");
        Graph.Children.Add(line);
        var arrow = new Polygon
        {
            Points = [output, new Point(output.X + 6, output.Y - 4), new Point(output.X + 6, output.Y + 4)],
            IsHitTestVisible = false
        };
        arrow.SetResourceReference(Shape.FillProperty, "SecondaryInk");
        Graph.Children.Add(arrow);
    }

    private Border AddCard(Placement placement)
    {
        var operation = placement.Operator;
        var labels = new StackPanel();
        labels.Children.Add(new TextBlock
        {
            Text = operation.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold
        });
        if (operation.Table is not null || operation.Index is not null)
        {
            var subject = string.Join(" · ", new[] { operation.Table, operation.Index }.OfType<string>());
            labels.Children.Add(new TextBlock { Text = subject, TextTrimming = TextTrimming.CharacterEllipsis });
        }
        AddMetrics(PlanDisplay.Estimates(operation));
        AddMetrics(PlanDisplay.Runtime(operation, _plan.Format == "TREE"));

        var button = new Button
        {
            Content = labels,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Style = (Style)FindResource("PlanOperatorButton"),
            ToolTip = operation.Name
        };
        AutomationProperties.SetName(button, $"{operation.Name} {operation.Table}".Trim());
        var card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = button
        };
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        button.Click += (_, _) => SelectOperator(operation, card);
        Canvas.SetLeft(card, placement.Location.X);
        Canvas.SetTop(card, placement.Location.Y);
        Graph.Children.Add(card);
        return card;

        void AddMetrics(string text)
        {
            if (text.Length > 0)
            {
                var caption = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
                caption.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryInk");
                labels.Children.Add(caption);
            }
        }
    }

    private void SelectOperator(PlanOperator operation, Border card)
    {
        _selectedCard?.SetResourceReference(Border.BorderBrushProperty, "Line");
        _selectedCard = card;
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        OperatorTitle.Text = operation.Name;
        OperatorDetails.Text = PlanDisplay.Describe(operation, _plan.Format == "TREE");
    }

    private void SelectPlanView(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, PlanViews) && PlanViews.SelectedItem == RawTab && RawJson is not null &&
            RawJson.Text.Length == 0)
        {
            RawJson.Text = _plan.Raw;
        }
    }

    private sealed record Placement(PlanOperator Operator, Point Location);
}
