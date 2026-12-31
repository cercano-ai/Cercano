using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Cercano.Desktop;

public partial class MainWindow
{
    private TranscriptRows? findRows;
    private IInputElement? findReturnFocus;
    private readonly Dictionary<TranscriptRow, int> findCounts = new();
    private readonly List<(int Row, TranscriptRow Entry, long Start, int Count)> findMatches = new();
    private string findText = "";
    private int findActive = -1, findOccurrence;
    private long findTotal;
    private bool findRefreshPending;
    private bool findRowsChanged;

    private void InitializeFind()
    {
        AddHandler(KeyDownEvent, FindKeyDown, RoutingStrategies.Tunnel);
        FindQuery.TextChanged += (_, _) => RefreshFind();
        FindPrevious.Click += (_, _) => MoveFind(-1);
        FindNext.Click += (_, _) => MoveFind(1);
        FindClose.Click += (_, _) => CloseFind();
        MainHistory.DataContextChanged += (_, _) => QueueFindRefresh();
        TaskHistory.DataContextChanged += (_, _) => QueueFindRefresh();
        MainTranscriptPane.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) QueueFindRefresh();
        };
        WorkspaceGrid.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) QueueFindRefresh();
        };
        Closed += (_, _) => CloseFind(restoreFocus: false);
        UpdateFindCount();
    }

    private void FindKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || ProjectOrganizerOpen || HelpOverlay.IsVisible || PreviewOverlay.IsVisible || !WorkspaceGrid.IsVisible || SettingsRoot.IsVisible || DataContext is not WorkspaceViewModel { ChangingChat: false }) return;
        if (DesktopShortcuts.Find.Matches(e))
        {
            OpenFindBar("");
        }
        else if (FindBar.IsVisible && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            CloseFind();
        else if (FindBar.IsVisible && FindQuery.IsFocused && e.Key == Key.Enter &&
                 e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
            MoveFind(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
        else return;
        e.Handled = true;
    }

    // Shared by the keyboard shortcut and the "/search" command. Callers own the
    // Help/Settings/WorkspaceGrid guards; query may be "" to keep the previous text.
    private void OpenFindBar(string query)
    {
        OpenExpandedChat(focus: false); // The bar is part of the chat pane.
        if (!FindBar.IsVisible)
        {
            findReturnFocus = FocusManager?.GetFocusedElement();
            FindBar.IsVisible = true;
        }
        if (query.Length != 0) FindQuery.Text = query;
        RefreshFind();
        FindQuery.Focus();
        FindQuery.SelectAll();
    }

    private void CloseFind(bool restoreFocus = true)
    {
        var restore = restoreFocus && FindBar.IsKeyboardFocusWithin;
        FindBar.IsVisible = false;
        FindQuery.Text = "";
        SetFindRows(null);
        findText = "";
        UpdateFindCount();
        if (restore && findReturnFocus is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } control)
            control.Focus();
        findReturnFocus = null;
    }

    private void SetFindRows(TranscriptRows? rows)
    {
        if (findRows != null)
        {
            findRows.Inserted -= FindRowsInserted;
            findRows.Updated -= FindRowUpdated;
        }
        findRows = rows;
        findCounts.Clear();
        findMatches.Clear();
        findActive = -1;
        findTotal = 0;
        if (rows == null) return;
        rows.Inserted += FindRowsInserted;
        rows.Updated += FindRowUpdated;
    }

    private void FindRowsInserted(int _)
    {
        findRowsChanged = true;
        QueueFindRefresh();
    }

    private void FindRowUpdated(TranscriptRow row)
    {
        findCounts.Remove(row);
        findRowsChanged = true;
        QueueFindRefresh();
    }

    // History can publish a page or several streaming deltas in one UI turn.
    private void QueueFindRefresh()
    {
        if (!FindBar.IsVisible || !WorkspaceGrid.IsVisible || findRefreshPending) return;
        findRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            findRefreshPending = false;
            RefreshFind();
        }, DispatcherPriority.Background);
    }

    private void RefreshFind()
    {
        if (!FindBar.IsVisible || !WorkspaceGrid.IsVisible) return;
        var transcript = VisibleTranscript;
        var sourceChanged = transcript?.Rows != findRows;
        if (sourceChanged) SetFindRows(transcript?.Rows);
        var query = FindQuery.Text ?? "";
        if (!sourceChanged && !findRowsChanged && query == findText) return;
        findRowsChanged = false;
        if (query != findText)
        {
            findText = query;
            findCounts.Clear();
            findActive = -1;
        }
        var previous = findActive < 0 ? default : findMatches[findActive];
        findMatches.Clear();
        findActive = -1;
        findTotal = 0;
        if (query.Length != 0 && findRows is { } rows)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (!findCounts.TryGetValue(row, out var count))
                    findCounts[row] = count = CountFindMatches(row, query);
                if (count == 0) continue;
                if (row == previous.Entry && findOccurrence < count)
                    findActive = findMatches.Count;
                findMatches.Add((i, row, findTotal, count));
                findTotal += count;
            }
        }
        if (findActive < 0 && findMatches.Count > 0)
        {
            findActive = findOccurrence = 0;
            transcript?.ScrollToRow(findMatches[0].Entry);
        }
        UpdateFindCount();
    }

    private void MoveFind(int direction)
    {
        RefreshFind();
        if (!FindBar.IsVisible || !WorkspaceGrid.IsVisible || findMatches.Count == 0) return;
        findOccurrence += direction;
        if (findOccurrence < 0)
        {
            findActive = findActive == 0 ? findMatches.Count - 1 : findActive - 1;
            findOccurrence = findMatches[findActive].Count - 1;
        }
        else if (findOccurrence >= findMatches[findActive].Count)
        {
            findActive = (findActive + 1) % findMatches.Count;
            findOccurrence = 0;
        }
        VisibleTranscript?.ScrollToRow(findMatches[findActive].Entry);
        UpdateFindCount();
    }

    private void UpdateFindCount()
    {
        FindCount.Text = findText.Length == 0 ? "" : findMatches.Count == 0 ? "No matches"
            : $"{findMatches[findActive].Start + findOccurrence + 1} of {findTotal}";
        FindPrevious.IsEnabled = FindNext.IsEnabled = findMatches.Count != 0;
    }

    private static int CountFindMatches(TranscriptRow row, string query)
    {
        // Search only user/assistant bodies, just like terminal Find. User rows
        // with saved blocks render the text blocks instead of the flat body.
        return row.Kind switch
        {
            TranscriptKind.User when row.Blocks is { } blocks => blocks.Sum(block =>
                block.Data == null ? CountOccurrences(block.Text, query) : 0),
            TranscriptKind.User or TranscriptKind.Assistant => CountOccurrences(row.Text, query),
            _ => 0
        };
    }

    private static int CountOccurrences(string text, string query)
    {
        // Soft wraps don't change desktop text. At explicit line breaks, keep
        // a word separator, but never match across a blank line or text block.
        var normalized = text.ReplaceLineEndings("\n");
        if (!normalized.Contains('\n')) return CountInParagraph(text.AsSpan(), query);
        int count = 0;
        var paragraph = new StringBuilder();
        foreach (var line in normalized.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                count += CountInParagraph(paragraph.ToString().AsSpan(), query);
                paragraph.Clear();
            }
            else
            {
                if (paragraph.Length != 0) paragraph.Append(' ');
                paragraph.Append(line.AsSpan().TrimEnd(" \t"));
            }
        }
        return count + CountInParagraph(paragraph.ToString().AsSpan(), query);
    }

    private static int CountInParagraph(ReadOnlySpan<char> text, string query)
    {
        if (text.IsEmpty) return 0;
        int count = 0;
        if (Ascii.IsValid(text) && Ascii.IsValid(query))
        {
            while (text.IndexOf(query, StringComparison.OrdinalIgnoreCase) is var index && index >= 0)
            {
                // CRLF is already projected above; other ASCII characters are
                // individual graphemes, so the ordinal search can skip ahead.
                count++;
                text = text[(index + query.Length)..];
            }
            return count;
        }

        var needle = StringInfo.ParseCombiningCharacters(query);
        while (!text.IsEmpty)
        {
            var first = StringInfo.GetNextTextElementLength(text);
            var rest = text;
            int matched = 0;
            for (; matched < needle.Length && !rest.IsEmpty; matched++)
            {
                var length = StringInfo.GetNextTextElementLength(rest);
                var end = matched + 1 < needle.Length ? needle[matched + 1] : query.Length;
                if (!EqualFold(rest[..length], query.AsSpan(needle[matched]..end))) break;
                rest = rest[length..];
            }
            if (matched == needle.Length)
            {
                count++;
                text = rest;
            }
            else text = text[first..];
        }
        return count;
    }

    private static bool EqualFold(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        var a = left.EnumerateRunes();
        var b = right.EnumerateRunes();
        while (a.MoveNext())
            if (!b.MoveNext() || Fold(a.Current) != Fold(b.Current)) return false;
        return !b.MoveNext();
    }

    // Compare Unicode case pairs without culture, accent normalization or
    // multi-character expansions. Dotted/dotless I have no default fold pair.
    private static Rune Fold(Rune value) => value.Value is 0x130 or 0x131
        ? value : Rune.ToLowerInvariant(Rune.ToUpperInvariant(value));
}
