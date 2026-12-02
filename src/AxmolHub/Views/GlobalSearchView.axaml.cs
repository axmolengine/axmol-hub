using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Path = Avalonia.Controls.Shapes.Path;

namespace AxmolHub;

/// <summary>
/// Floating command palette and universal search surface modeled after GitHub Copilot Desktop.
/// Displays grouped chats, settings, workspaces/projects, and actions with keyboard navigation.
/// </summary>
public partial class GlobalSearchView : UserControl
{
    private readonly Func<string, IReadOnlyList<GlobalSearchGroup>> _queryProvider;
    private readonly Action _closeRequested;
    private readonly Action<Action> _executeAction;
    private readonly List<GlobalSearchItem> _flatItems = [];
    private readonly List<Button> _rowButtons = [];
    private int _selectedIndex = -1;
    private Point? _lastPointerPosition;

    public GlobalSearchView()
    {
        _queryProvider = _ => [];
        _closeRequested = () => { };
        _executeAction = action => action();
        InitializeComponent();
    }

    internal GlobalSearchView(
        Func<string, IReadOnlyList<GlobalSearchGroup>> queryProvider,
        Action closeRequested,
        Action<Action> executeAction)
    {
        _queryProvider = queryProvider;
        _closeRequested = closeRequested;
        _executeAction = executeAction;
        InitializeComponent();

        // Listen on the Text property rather than TextChanged so programmatic assignments in tests
        // trigger the exact same refresh path as live typing.
        SearchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) Refresh();
        };
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);

        Refresh();
    }

    internal string QueryText => SearchBox.Text ?? "";
    internal IReadOnlyList<GlobalSearchItem> VisibleItems => _flatItems;
    internal GlobalSearchItem? SelectedItem =>
        _selectedIndex >= 0 && _selectedIndex < _flatItems.Count ? _flatItems[_selectedIndex] : null;

    internal void FocusInput()
    {
        if (!SearchBox.IsEffectivelyVisible) return;
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text?.Length ?? 0;
    }

    internal void SetQuery(string query)
    {
        SearchBox.Text = query;
        Refresh();
    }

    internal void Refresh()
    {
        SearchBox.PlaceholderText = HubStrings.Get("GlobalSearchPlaceholder");
        EmptyLabel.Text = HubStrings.Get("GlobalSearchEmpty");

        var groups = _queryProvider(SearchBox.Text ?? "");
        ResultsPanel.Children.Clear();
        _flatItems.Clear();
        _rowButtons.Clear();
        _selectedIndex = -1;
        _lastPointerPosition = null;

        var firstGroup = true;
        foreach (var group in groups)
        {
            if (group.Items.Count == 0) continue;

            var header = new TextBlock
            {
                Text = group.Label,
                Classes = { "palette-group" },
                Margin = firstGroup ? new Thickness(10, 6, 10, 5) : new Thickness(10, 12, 10, 5),
            };
            ResultsPanel.Children.Add(header);
            firstGroup = false;

            foreach (var item in group.Items)
            {
                var index = _flatItems.Count;
                _flatItems.Add(item);
                var row = BuildRow(item, index);
                _rowButtons.Add(row);
                ResultsPanel.Children.Add(row);
            }
        }

        EmptyLabel.IsVisible = _flatItems.Count == 0;
        if (_flatItems.Count > 0)
        {
            SetSelectedIndex(0, scrollIntoView: false);
        }

        ResultsScroll.Offset = default;
    }

    internal void MoveSelection(int delta, bool wrap = true)
    {
        if (_flatItems.Count == 0) return;
        var count = _flatItems.Count;
        int next;
        if (_selectedIndex < 0)
        {
            next = delta >= 0 ? 0 : count - 1;
        }
        else if (wrap)
        {
            next = ((_selectedIndex + delta) % count + count) % count;
        }
        else
        {
            next = Math.Clamp(_selectedIndex + delta, 0, count - 1);
        }

        SetSelectedIndex(next, scrollIntoView: true);
    }

    internal bool ExecuteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _flatItems.Count) return false;
        ExecuteItem(_flatItems[_selectedIndex]);
        return true;
    }

    internal bool ExecuteById(string id)
    {
        var item = _flatItems.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (item is null) return false;
        ExecuteItem(item);
        return true;
    }

    private void ExecuteItem(GlobalSearchItem item)
        => _executeAction(item.Execute);

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                MoveSelection(+1, wrap: true);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1, wrap: true);
                e.Handled = true;
                break;
            case Key.PageDown:
                MoveSelection(+6, wrap: false);
                e.Handled = true;
                break;
            case Key.PageUp:
                MoveSelection(-6, wrap: false);
                e.Handled = true;
                break;
            case Key.Tab:
                // Keep keyboard focus trapped in the search box while the palette overlay is open.
                e.Handled = true;
                break;
            case Key.Enter:
                if (ExecuteSelected()) e.Handled = true;
                break;
            case Key.Escape:
                _closeRequested();
                e.Handled = true;
                break;
        }
    }

    private void SetSelectedIndex(int index, bool scrollIntoView)
    {
        if (_selectedIndex >= 0 && _selectedIndex < _rowButtons.Count)
        {
            _rowButtons[_selectedIndex].Classes.Set("selected", false);
        }

        _selectedIndex = index;
        if (_selectedIndex >= 0 && _selectedIndex < _rowButtons.Count)
        {
            var button = _rowButtons[_selectedIndex];
            button.Classes.Set("selected", true);
            if (scrollIntoView)
            {
                Dispatcher.UIThread.Post(() => button.BringIntoView(), DispatcherPriority.Loaded);
            }
        }
    }

    private Button BuildRow(GlobalSearchItem item, int index)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("22,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var visual = BuildVisual(item);
        visual.HorizontalAlignment = HorizontalAlignment.Center;
        visual.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(visual, 0);
        grid.Children.Add(visual);

        var title = new TextBlock
        {
            Text = item.Title,
            Classes = { "palette-title" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 12, 0),
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var rightText = item.ShortcutHint ?? item.SecondaryText;
        if (rightText is { Length: > 0 })
        {
            var meta = new TextBlock
            {
                Text = rightText,
                Classes = { "palette-meta" },
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 2, 0),
            };
            Grid.SetColumn(meta, 2);
            grid.Children.Add(meta);
        }

        var button = new Button
        {
            Classes = { "palette-row" },
            Content = grid,
            Tag = item.Id,
        };
        button.Click += (_, _) => ExecuteItem(item);
        button.PointerMoved += (_, e) =>
        {
            var pos = e.GetPosition(this);
            if (_lastPointerPosition is { } prev
                && Math.Abs(pos.X - prev.X) < 1
                && Math.Abs(pos.Y - prev.Y) < 1)
            {
                return;
            }
            _lastPointerPosition = pos;
            if (_selectedIndex != index) SetSelectedIndex(index, scrollIntoView: false);
        };
        return button;
    }

    private static Control BuildVisual(GlobalSearchItem item) => item.Visual switch
    {
        GlobalSearchVisualKind.ChatPendingApproval => BuildStatusCircle("Hub.StatusWorking", filledDot: false, exclamation: true),
        GlobalSearchVisualKind.ChatRunning => BuildStatusCircle("Hub.StatusWorking", filledDot: true, exclamation: false),
        GlobalSearchVisualKind.ChatArchived => BuildStatusCircle("Hub.TextTertiary", filledDot: false, exclamation: false),
        GlobalSearchVisualKind.ChatIdle => BuildIdleDot(),
        _ => BuildIcon(item.IconKey ?? "Hub.Icon.Search"),
    };

    private static Control BuildIdleDot()
    {
        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Opacity = 0.65,
        };
        dot.Bind(Shape.FillProperty, new DynamicResourceExtension("Hub.TextTertiary"));
        return dot;
    }

    private static Control BuildStatusCircle(string brushKey, bool filledDot, bool exclamation)
    {
        if (filledDot)
        {
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
            };
            dot.Bind(Shape.FillProperty, new DynamicResourceExtension(brushKey));
            return dot;
        }

        var host = new Grid { Width = 14, Height = 14 };
        var ring = new Ellipse
        {
            Width = 13,
            Height = 13,
            Fill = Brushes.Transparent,
            StrokeThickness = 1.4,
        };
        ring.Bind(Shape.StrokeProperty, new DynamicResourceExtension(brushKey));
        host.Children.Add(ring);

        if (exclamation)
        {
            var mark = new TextBlock
            {
                Text = "!",
                FontSize = 9.5,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -0.5, 0, 0),
            };
            mark.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
            host.Children.Add(mark);
        }

        return host;
    }

    private static Control BuildIcon(string resourceKey)
    {
        var path = new Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Classes = { "palette-icon" },
        };
        if (Application.Current?.TryFindResource(resourceKey, out var resource) == true
            && resource is Geometry geometry)
        {
            path.Data = geometry;
        }

        return path;
    }
}
