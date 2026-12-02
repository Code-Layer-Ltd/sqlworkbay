using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class RoutineInspectorPane : UserControl
{
    internal RoutineInspectorPane(string Target, RoutineDefinition DefinitionArgument)
    {
        InitializeComponent();
        RoutineName.Text = Target;
        Note.Text = DefinitionArgument.Note ?? "";
        Note.Visibility = DefinitionArgument.Note is null ? Visibility.Collapsed : Visibility.Visible;
        if (DefinitionArgument.Sql is { } Sql)
        {
            Definition.Text = Sql;
            Definition.Visibility = Visibility.Visible;
        }
    }

    internal RoutineInspectorPane(string Target, RoutineDependencies DependenciesArgument, Func<string, string> Quote)
    {
        InitializeComponent();
        RoutineName.Text = Target;
        Note.Text = DependenciesArgument.Entries.Count == 0 ? $"No dependencies returned. {DependenciesArgument.Note}" : DependenciesArgument.Note;
        Dependencies.ItemsSource = DependenciesArgument.Entries.Select(Dependency =>
            new DependencyRow(Dependency.ReferencedBy ? "Referenced by" : "References", QualifiedName(Dependency, Quote),
                Dependency.Type)).ToArray();
        Dependencies.Visibility = DependenciesArgument.Entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string QualifiedName(RoutineDependency Dependency, Func<string, string> Quote) =>
        string.Join(".", new[] { Dependency.Server, Dependency.Database, Dependency.Schema, Dependency.Name }
            .SkipWhile(Part => Part is null).Select(Part => Part is null ? "" : Quote(Part)));

    private sealed record DependencyRow(string Direction, string ObjectName, string Type);
}
