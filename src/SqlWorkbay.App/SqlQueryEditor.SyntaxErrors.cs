using System.Data.Common;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    private const int SyntaxCheckDocumentLimit = 64 * 1024;
    private readonly DispatcherTimer SyntaxCheckTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer SyntaxToolTipTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
    private CancellationTokenSource? SyntaxCheckRequest;
    private SqlDiagnostic? LiveSyntaxError;
    private SqlDiagnostic? ExecutionSyntaxError;
    private ToolTip? SyntaxToolTip;

    internal SqlDiagnostic? SyntaxDiagnostic => ExecutionSyntaxError ?? LiveSyntaxError;
    internal SqlTextSpan? SyntaxErrorRange => SyntaxDiagnostic?.Range;
    internal Func<SqlTableReference, CancellationToken, Task<string?>>? FindMissingTableAsync { get; set; }

    internal void ShowSyntaxError(SqlDiagnostic Error)
    {
        ClearExecutedStatement();
        CloseSyntaxToolTip();
        ExecutionSyntaxError = Error;
        if (IsLoaded)
        {
            int Line = GetLineIndexFromCharacterIndex(Error.Range.Start);
            if (Line >= 0 && (Line < GetFirstVisibleLineIndex() || Line > GetLastVisibleLineIndex()))
            {
                ScrollToLine(Line);
            }
        }
        InvalidateSyntax();
    }

    internal void ClearSyntaxError()
    {
        if (ExecutionSyntaxError is not null)
        {
            ExecutionSyntaxError = null;
            CloseSyntaxToolTip();
            InvalidateSyntax();
        }
    }

    private void ScheduleSyntaxCheck()
    {
        CancelSyntaxCheck();
        if (LiveSyntaxError is not null)
        {
            LiveSyntaxError = null;
            CloseSyntaxToolTip();
            InvalidateSyntax();
        }
        if (Syntax is not null && Text.Length is > 0 and <= SyntaxCheckDocumentLimit &&
            DatabaseProviders.Get(Engine).Dialect.SupportsSyntaxChecks)
        {
            SyntaxCheckTimer.Start();
        }
    }

    internal void RefreshTableDiagnostics()
    {
        if (DatabaseProviders.Get(Engine).Dialect.AnalyzeSql is not null)
        {
            ScheduleSyntaxCheck();
        }
    }

    internal string? SyntaxMessageAt(Point Position) => Syntax?.IsOverError(Position) == true ? SyntaxDiagnostic?.Message : null;

    private void UpdateSyntaxToolTip()
    {
        if (!IsMouseOver || Mouse.LeftButton == MouseButtonState.Pressed || SyntaxMessageAt(Mouse.GetPosition(this)) is null)
        {
            CloseSyntaxToolTip();
        }
        else if (SyntaxToolTip?.IsOpen != true && !SyntaxToolTipTimer.IsEnabled)
        {
            SyntaxToolTipTimer.Start();
        }
    }

    private void OpenSyntaxToolTip(object? Sender, EventArgs E)
    {
        SyntaxToolTipTimer.Stop();
        if (!IsMouseOver || SyntaxMessageAt(Mouse.GetPosition(this)) is not { } Message)
        {
            return;
        }

        SyntaxToolTip ??= new ToolTip
        {
            PlacementTarget = this,
            Placement = PlacementMode.Mouse,
            IsHitTestVisible = false,
            Content = new TextBlock { MaxWidth = 420, TextWrapping = TextWrapping.Wrap }
        };
        ((TextBlock)SyntaxToolTip.Content).Text = Message;
        SyntaxToolTip.IsOpen = true;
    }

    private void CloseSyntaxToolTip()
    {
        SyntaxToolTipTimer.Stop();
        if (SyntaxToolTip is { IsOpen: true } Tip)
        {
            Tip.IsOpen = false;
        }
    }

    private void CancelSyntaxCheck()
    {
        SyntaxCheckTimer.Stop();
        var Previous = SyntaxCheckRequest;
        SyntaxCheckRequest = null;
        Previous?.Cancel();
    }

    private async void CheckSyntaxAsync(object? Sender, EventArgs E)
    {
        SyntaxCheckTimer.Stop();
        var Provider = DatabaseProviders.Get(Engine);
        using var Request = new CancellationTokenSource();
        SyntaxCheckRequest = Request;
        string Sql = Text;
        var Token = Request.Token;
        try
        {
            var Analysis = await Task.Run(() => Provider.Dialect.Analyze(Sql, Token), Token);
            Token.ThrowIfCancellationRequested();
            var Diagnostic = Analysis.SyntaxError;
            if (Diagnostic is null && Analysis.Table is { } Table && FindMissingTableAsync is { } Find &&
                await Find(Table, Token) is { } Message)
            {
                Diagnostic = new SqlDiagnostic(Table.Range, Message);
            }
            if (ReferenceEquals(SyntaxCheckRequest, Request))
            {
                LiveSyntaxError = Diagnostic;
                InvalidateSyntax();
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
        }
        catch (Exception Error) when (Provider.IsMetadataError?.Invoke(Error) == true ||
            Error is DbException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            // Catalog access can fail independently of local syntax checking.
        }
        finally
        {
            if (ReferenceEquals(SyntaxCheckRequest, Request))
            {
                SyntaxCheckRequest = null;
            }
        }
    }
}
