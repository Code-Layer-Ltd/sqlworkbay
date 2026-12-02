using System.Windows;
using System.Windows.Controls;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public partial class RoutineInspectorPane : UserControl
{
    internal RoutineInspectorPane(string target, RoutineDefinition definition)
    {
        InitializeComponent();
        RoutineName.Text = target;
        Note.Text = definition.Note ?? "";
        Note.Visibility = definition.Note is null ? Visibility.Collapsed : Visibility.Visible;
        if (definition.Sql is { } sql)
        {
            Definition.Text = sql;
            Definition.Visibility = Visibility.Visible;
        }
    }

    internal RoutineInspectorPane(string target, RoutineDependencies dependencies, Func<string, string> quote)
    {
        InitializeComponent();
        RoutineName.Text = target;
        Note.Text = dependencies.Entries.Count == 0 ? $"No dependencies returned. {dependencies.Note}" : dependencies.Note;
        Dependencies.ItemsSource = dependencies.Entries.Select(dependency =>
            new DependencyRow(dependency.ReferencedBy ? "Referenced by" : "References", QualifiedName(dependency, quote),
                dependency.Type)).ToArray();
        Dependencies.Visibility = dependencies.Entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string QualifiedName(RoutineDependency dependency, Func<string, string> quote) =>
        string.Join(".", new[] { dependency.Server, dependency.Database, dependency.Schema, dependency.Name }
            .SkipWhile(part => part is null).Select(part => part is null ? "" : quote(part)));

    private sealed record DependencyRow(string Direction, string ObjectName, string Type);
}
