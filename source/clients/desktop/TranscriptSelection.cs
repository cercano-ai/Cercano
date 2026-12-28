using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Cercano.Desktop;

/// <summary>
/// Coordinates selection across the selectable blocks of the realized transcript rows.
/// The pressed block captures the pointer; the shared ancestor observes that route and
/// uses the pointer position to extend the selection into other blocks and rows.
/// </summary>
internal sealed class TranscriptSelection
{
    private static readonly ConditionalWeakTable<Control, TranscriptSelection> Coordinators = new();

    public static TranscriptSelection For(Control owner) => Coordinators.GetValue(owner, static control => new(control));

    private sealed class Region
    {
        public required TranscriptTemplate Row;
        public required SelectableTextBlock Block;
        public int Start;
        public int End;
    }

    private readonly Control _owner;
    private readonly List<Region> _regions = [];
    private Region? _anchor;
    private int _anchorOffset;

    /// <summary>Any block currently carries a coordinator-owned range.</summary>
    private bool _active;

    private TranscriptSelection(Control owner)
    {
        _owner = owner;
        Attach();
    }

    private void Attach()
    {
        _owner.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        _owner.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        _owner.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        _owner.AddHandler(SelectableTextBlock.CopyingToClipboardEvent, OnCopying, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // A rebuilt or unrealized row cannot contribute stale offsets to a selection.
    // Unrelated row changes leave the current range alone.
    public void Reset(TranscriptTemplate row)
    {
        if (_anchor?.Row == row || _regions.Any(r => r.Row == row && r.Start != r.End))
        {
            Clear();
        }

        _regions.RemoveAll(r =>
        {
            if (r.Row != row) return false;
            r.Block.SelectionStart = 0;
            r.Block.SelectionEnd = 0;
            return true;
        });
    }

    /// <summary>Selected text in visual reading order across blocks, or empty when nothing is selected.</summary>
    private string Compose()
    {
        if (!_active)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var region in _regions)
        {
            var text = BlockText(region.Block);
            var start = Math.Clamp(region.Start, 0, text.Length);
            var end = Math.Clamp(region.End, 0, text.Length);
            if (start == end)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(text, start, end - start);
        }

        return sb.ToString();
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && (source is CodeCopyButton || source.FindAncestorOfType<CodeCopyButton>() != null))
        {
            return; // The code action is independent of the user's text selection.
        }

        if (e.Source is not SelectableTextBlock)
        {
            // Presses elsewhere in the transcript (toggles, buttons) collapse the selection, as usual.
            if (_active)
            {
                Clear();
            }

            return;
        }

        if (e.ClickCount > 1 || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            // Double/triple click and Shift+click keep SelectableTextBlock's own word/SelectAll/
            // extend behavior, which already ran before this ancestor handler. Drop only the
            // coordinator's bookkeeping so stale composed text can't shadow the native selection,
            // and clear highlights on blocks the native press did not touch.
            foreach (var r in _regions)
            {
                r.Start = 0;
                r.End = 0;
                if (!ReferenceEquals(r.Block, e.Source))
                {
                    r.Block.SelectionStart = 0;
                    r.Block.SelectionEnd = 0;
                }
            }

            _anchor = null;
            _active = false;
            return;
        }

        if (!e.GetCurrentPoint(_owner).Properties.IsLeftButtonPressed)
        {
            return;
        }

        RegisterAll();
        var block = (SelectableTextBlock)e.Source;
        if (_regions.Find(r => r.Block == block) is not { } anchor)
        {
            return;
        }

        // A plain press collapses any previous selection, including in other rows.
        Clear();
        SortRegions();
        _anchor = anchor;
        _anchorOffset = Math.Clamp(OffsetOf(block, e.GetPosition(block)), 0, BlockText(block).Length);
    }

    private void Clear()
    {
        _anchor = null;
        _active = false;
        foreach (var region in _regions)
        {
            region.Start = 0;
            region.End = 0;
            region.Block.SelectionStart = 0;
            region.Block.SelectionEnd = 0;
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_anchor is not { } anchor)
        {
            return;
        }

        var relative = (Visual?)e.Pointer.Captured ?? _owner;
        if (!e.GetCurrentPoint(relative).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(_owner);
        if (Hit(point) is not { } region)
        {
            return;
        }

        var block = region.Block;
        var cursorIndex = _regions.IndexOf(region);
        var cursorOffset = Math.Clamp(OffsetOf(block, e.GetPosition(block)), 0, BlockText(block).Length);
        Apply(_regions.IndexOf(anchor), _anchorOffset, cursorIndex, cursorOffset);
        _active = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_anchor is null)
        {
            return;
        }

        _anchor = null;
        if (Compose().Length == 0)
        {
            _active = false;
        }
    }

    /// <summary>
    /// Intercepts per-block copy (Cmd+C) so the clipboard gets the composed selection across
    /// blocks in reading order. Selections the coordinator does not own (word/SelectAll) fall
    /// through to SelectableTextBlock's default copy.
    /// </summary>
    private void OnCopying(object? sender, RoutedEventArgs e)
    {
        var text = Compose();
        if (text.Length == 0)
        {
            return;
        }

        e.Handled = true;
        if (TopLevel.GetTopLevel(_owner)?.Clipboard is { } clipboard)
        {
            _ = clipboard.SetTextAsync(text);
        }
    }

    /// <summary>Writes the normalized reading-order range into every tracked block.</summary>
    private void Apply(int anchorIndex, int anchorOffset, int cursorIndex, int cursorOffset)
    {
        if (anchorIndex > cursorIndex || (anchorIndex == cursorIndex && anchorOffset > cursorOffset))
        {
            (anchorIndex, anchorOffset, cursorIndex, cursorOffset) = (cursorIndex, cursorOffset, anchorIndex, anchorOffset);
        }

        for (var i = 0; i < _regions.Count; i++)
        {
            var region = _regions[i];
            var length = BlockText(region.Block).Length;
            int start, end;
            if (i < anchorIndex || i > cursorIndex)
            {
                start = 0;
                end = 0;
            }
            else if (i == anchorIndex && i == cursorIndex)
            {
                start = anchorOffset;
                end = cursorOffset;
            }
            else if (i == anchorIndex)
            {
                start = anchorOffset;
                end = length;
            }
            else if (i == cursorIndex)
            {
                start = 0;
                end = cursorOffset;
            }
            else
            {
                start = 0;
                end = length;
            }

            region.Start = start;
            region.End = end;
            region.Block.SelectionStart = start;
            region.Block.SelectionEnd = end;
        }
    }

    /// <summary>The block whose bounds contain <paramref name="point"/> (owner space), else the nearest one.</summary>
    private Region? Hit(Point point)
    {
        Region? nearest = null;
        var best = double.MaxValue;
        foreach (var region in _regions)
        {
            var block = region.Block;
            if (!block.IsAttachedToVisualTree())
            {
                continue;
            }

            if (block.TranslatePoint(default, _owner) is not { } origin)
            {
                continue;
            }

            var bounds = new Rect(origin, origin + new Vector(block.Bounds.Width, block.Bounds.Height));
            if (bounds.Contains(point))
            {
                return region;
            }

            var distance = Math.Abs(origin.Y + block.Bounds.Height / 2 - point.Y);
            if (distance < best)
            {
                best = distance;
                nearest = region;
            }
        }

        return nearest;
    }

    private void RegisterAll()
    {
        // Only visit the current visual children; never ask the virtualizer for more rows.
        var tracked = _regions.Select(r => r.Block).ToHashSet();
        var rows = _owner is TranscriptTemplate standalone
            ? new[] { standalone }
            : _owner.GetVisualChildren().OfType<TranscriptTemplate>();
        foreach (var row in rows)
        {
            foreach (var block in row.GetVisualDescendants().OfType<SelectableTextBlock>())
            {
                if (tracked.Add(block)) _regions.Add(new Region { Row = row, Block = block });
            }
        }
    }

    private void SortRegions()
    {
        _regions.Sort((a, b) =>
        {
            var pa = a.Block.TranslatePoint(default, _owner) ?? default;
            var pb = b.Block.TranslatePoint(default, _owner) ?? default;
            var byY = pa.Y.CompareTo(pb.Y);
            return byY != 0 ? byY : pa.X.CompareTo(pb.X);
        });
    }

    /// <summary>Block text as selectable: full Text or concatenated inlines (markers included).</summary>
    private static string BlockText(SelectableTextBlock block)
    {
        return block.Text ?? block.Inlines?.Text ?? string.Empty;
    }

    /// <summary>Character position closest to <paramref name="point"/> in the block's layout.</summary>
    private static int OffsetOf(SelectableTextBlock block, Point point)
    {
        var layout = block.TextLayout;
        if (layout is null)
        {
            return 0;
        }

        return Math.Clamp(layout.HitTestPoint(point).TextPosition, 0, BlockText(block).Length);
    }
}
