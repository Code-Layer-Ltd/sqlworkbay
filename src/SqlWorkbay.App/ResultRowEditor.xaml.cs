using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SqlWorkbay.Providers;

namespace SqlWorkbay.App;

public partial class ResultRowEditor : Window
{
    private readonly ResultRowDraft Draft;
    private readonly List<(ComboBox Mode, TextBox Value)> Inputs = [];

    internal ResultRowEditor(ResultRowDraft DraftArgument, string TitleArgument)
    {
        InitializeComponent();
        Draft = DraftArgument;
        Title = TitleArgument;
        ActionNote.Text = Draft.Action == ResultRowAction.Duplicate
            ? "Choose which values to copy from the source row. Generated values are assigned by the database."
            : "Enter values or use the database defaults. Generated values are assigned by the database.";
        foreach (var Column in Draft.Columns)
        {
            AddField(Column);
        }
    }

    internal ResultRowWrite? Write { get; private set; }

    private void AddField(ResultRowColumn Column)
    {
        var Panel = new Grid { Margin = new Thickness(0, 0, 5, 6) };
        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(115) });
        Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        var Label = new TextBlock { Text = Column.Name + " · " + Column.Type, TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = Column.Name + " · " + Column.Type, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        var Options = new List<ModeChoice>();
        if (Column.HasDefault || Column.AllowsNull) Options.Add(new("Default", ResultValueMode.Default));
        if (Draft.Action == ResultRowAction.Duplicate) Options.Add(new("Copy source", ResultValueMode.Source));
        if (Column.AllowsValue) Options.Add(new("Value", ResultValueMode.Value));
        if (Column.AllowsNull) Options.Add(new("NULL", ResultValueMode.Null));
        var Mode = new ComboBox { ItemsSource = Options, DisplayMemberPath = nameof(ModeChoice.Label), Margin = new Thickness(0, 0, 6, 0) };
        var Value = new TextBox { Padding = new Thickness(4, 2, 4, 2) };
        AutomationProperties.SetName(Mode, Column.Name + " input mode");
        AutomationProperties.SetName(Value, Column.Name + " value");
        Mode.SelectionChanged += (_, _) => Value.IsEnabled = Mode.SelectedItem is ModeChoice { Mode: ResultValueMode.Value };
        ResultValueMode Initial = Draft.Action == ResultRowAction.Duplicate && !Column.IsKey ? ResultValueMode.Source :
            Column.HasDefault || Column.AllowsNull ? ResultValueMode.Default : ResultValueMode.Value;
        Mode.SelectedItem = Options.FirstOrDefault(Option => Option.Mode == Initial);
        Value.IsEnabled = Mode.SelectedItem is ModeChoice { Mode: ResultValueMode.Value };
        Grid.SetColumn(Mode, 1);
        Grid.SetColumn(Value, 2);
        Panel.Children.Add(Label);
        Panel.Children.Add(Mode);
        Panel.Children.Add(Value);
        Fields.Children.Add(Panel);
        Inputs.Add((Mode, Value));
    }

    private void Preview(object Sender, RoutedEventArgs E)
    {
        try
        {
            Write = Draft.Build(Inputs.Select(Input => Input.Mode.SelectedItem is ModeChoice Choice ?
                new ResultRowInput(Choice.Mode, Choice.Mode == ResultValueMode.Value ? Input.Value.Text : null) :
                new ResultRowInput(ResultValueMode.Value, null)).ToArray());
            DialogResult = true;
        }
        catch (Exception Error) when (Error is InvalidOperationException or EncoderFallbackException)
        {
            Problem.Text = Error.Message;
        }
    }

    private sealed record ModeChoice(string Label, ResultValueMode Mode);
}
