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
    private readonly ExecutionPlan DisplayedPlan;
    private double CardHeight => DisplayedPlan.IsActual ? 92 : 72;
    internal ExecutionPlan Plan => DisplayedPlan;
    private Border? SelectedCard;

    internal ExecutionPlanPane(ExecutionPlan Plan)
    {
        DisplayedPlan = Plan;
        InitializeComponent();
        RawTab.Header = "_" + Plan.Format;
        string Kind = Plan.IsActual ? "Actual plan" : "Estimated plan";
        PlanStatus.Text = PlanDisplay.Join(Kind, Plan.GraphLimited ? "First 200 operators shown" : "Data flows right to left", Plan.Note);
        if (Plan.Root is null)
        {
            PlanViews.SelectedItem = RawTab;
            return;
        }

        DrawGraph(Plan.Root);
    }

    private void DrawGraph(PlanOperator Root)
    {
        var Placements = new List<Placement>();
        var Connections = new List<(Point Input, Point Output)>();
        double NextRow = MarginSize;
        Place(Root, 0);
        Graph.Width = Placements.Max(Item => Item.Location.X) + CardWidth + MarginSize;
        Graph.Height = NextRow - RowSpacing + MarginSize;
        foreach (var (Input, Output) in Connections)
        {
            DrawConnection(Input, Output);
        }

        foreach (var PlacementValue in Placements)
        {
            var Card = AddCard(PlacementValue);
            if (ReferenceEquals(PlacementValue.Operator, Root))
            {
                SelectOperator(PlacementValue.Operator, Card);
            }
        }

        Point Place(PlanOperator Operation, int Depth)
        {
            var Children = Operation.Children.Select(Child => Place(Child, Depth + 1)).ToArray();
            double Y;
            if (Children.Length == 0)
            {
                Y = NextRow;
                NextRow += CardHeight + RowSpacing;
            }
            else
            {
                Y = (Children[0].Y + Children[^1].Y) / 2;
            }
            var Position = new Point(MarginSize + (Depth * (CardWidth + ColumnSpacing)), Y);
            Placements.Add(new Placement(Operation, Position));
            foreach (var Child in Children)
            {
                Connections.Add((new Point(Child.X, Child.Y + (CardHeight / 2)),
                    new Point(Position.X + CardWidth, Position.Y + (CardHeight / 2))));
            }
            return Position;
        }
    }

    private void DrawConnection(Point Input, Point Output)
    {
        double Center = (Input.X + Output.X) / 2;
        var Line = new Polyline
        {
            Points = [Input, new Point(Center, Input.Y), new Point(Center, Output.Y), Output],
            StrokeThickness = 1.2,
            IsHitTestVisible = false
        };
        Line.SetResourceReference(Shape.StrokeProperty, "SecondaryInk");
        Graph.Children.Add(Line);
        var Arrow = new Polygon
        {
            Points = [Output, new Point(Output.X + 6, Output.Y - 4), new Point(Output.X + 6, Output.Y + 4)],
            IsHitTestVisible = false
        };
        Arrow.SetResourceReference(Shape.FillProperty, "SecondaryInk");
        Graph.Children.Add(Arrow);
    }

    private Border AddCard(Placement PlacementArgument)
    {
        var Operation = PlacementArgument.Operator;
        var Labels = new StackPanel();
        Labels.Children.Add(new TextBlock
        {
            Text = Operation.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold
        });
        if (Operation.Table is not null || Operation.Index is not null)
        {
            var Subject = string.Join(" · ", new[] { Operation.Table, Operation.Index }.OfType<string>());
            Labels.Children.Add(new TextBlock { Text = Subject, TextTrimming = TextTrimming.CharacterEllipsis });
        }
        AddMetrics(PlanDisplay.Estimates(Operation));
        AddMetrics(PlanDisplay.Runtime(Operation, DisplayedPlan.RuntimeLabels));

        var ButtonValue = new Button
        {
            Content = Labels,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Style = (Style)FindResource("PlanOperatorButton"),
            ToolTip = Operation.Name
        };
        AutomationProperties.SetName(ButtonValue, $"{Operation.Name} {Operation.Table}".Trim());
        var Card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = ButtonValue
        };
        Card.SetResourceReference(Border.BorderBrushProperty, "Line");
        Card.SetResourceReference(Border.BackgroundProperty, "Surface");
        ButtonValue.Click += (_, _) => SelectOperator(Operation, Card);
        Canvas.SetLeft(Card, PlacementArgument.Location.X);
        Canvas.SetTop(Card, PlacementArgument.Location.Y);
        Graph.Children.Add(Card);
        return Card;

        void AddMetrics(string TextArgument)
        {
            if (TextArgument.Length > 0)
            {
                var Caption = new TextBlock { Text = TextArgument, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
                Caption.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryInk");
                Labels.Children.Add(Caption);
            }
        }
    }

    private void SelectOperator(PlanOperator Operation, Border Card)
    {
        SelectedCard?.SetResourceReference(Border.BorderBrushProperty, "Line");
        SelectedCard = Card;
        Card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        OperatorTitle.Text = Operation.Name;
        OperatorDetails.Text = PlanDisplay.Describe(Operation, DisplayedPlan.RuntimeLabels);
    }

    private void SelectPlanView(object Sender, SelectionChangedEventArgs E)
    {
        if (ReferenceEquals(E.Source, PlanViews) && PlanViews.SelectedItem == RawTab && RawPlanText?.Text.Length == 0)
        {
            RawPlanText.Text = DisplayedPlan.Raw;
        }
    }

    private sealed record Placement(PlanOperator Operator, Point Location);
}
