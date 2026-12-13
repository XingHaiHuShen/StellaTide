using System.Windows;
using System.Windows.Controls;

namespace StellaTide.Views.Controls;

public partial class DetailedUsageView : System.Windows.Controls.UserControl
{
    private DetailedPluginCatalog? _catalog;
    private Slot[] _slots = [];

    public DetailedUsageView() => InitializeComponent();

    public event EventHandler? PluginSettingsRequested;

    internal bool HideScrollBars
    {
        get => DetailsScrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden;
        set => DetailsScrollViewer.VerticalScrollBarVisibility = value ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
    }

    internal void Attach(DetailedPluginCatalog catalog)
    {
        Detach();
        _catalog = catalog;
        _slots = catalog.Sections.Select(item => new Slot(item.Id, item.Section)).ToArray();
        _catalog.SelectionChanged += ApplySelection;
        ApplySelection();
    }

    internal void Detach()
    {
        if (_catalog is null)
        {
            return;
        }

        _catalog.SelectionChanged -= ApplySelection;
        foreach (var slot in _slots)
        {
            Unmount(slot);
        }
        _slots = [];
        _catalog = null;
    }

    private void ApplySelection()
    {
        var selection = _catalog!.Selection;
        var index = 0;
        // Subscribe replacements before retiring old views. A shared source
        // must not restart when its last consumer is swapped in one change.
        foreach (var slot in _slots)
        {
            if (slot.View is not null)
            {
                index++;
                continue;
            }

            if (selection.IsEnabled(slot.Id))
            {
                try
                {
                    Mount(slot, index);
                    index++;
                }
                catch (Exception ex)
                {
                    Unmount(slot);
                    _catalog.ReportError(ex);
                }
            }
        }

        foreach (var slot in _slots)
        {
            if (!selection.IsEnabled(slot.Id))
            {
                Unmount(slot);
            }
        }
        UpdateEmptyState();
    }

    private void Mount(Slot slot, int index)
    {
        var view = slot.Section.CreateView();
        view.Visibility = Visibility.Collapsed;
        slot.View = view;
        PluginHost.Children.Insert(index, view);
        slot.Subscription = slot.Section.Subscribe(context =>
        {
            view.DataContext = context;
            view.Visibility = context is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateEmptyState();
        });
    }

    private void Unmount(Slot slot)
    {
        if (slot.View is not { } view)
        {
            return;
        }

        slot.Subscription?.Dispose();
        slot.Subscription = null;
        slot.View = null;
        PluginHost.Children.Remove(view);
        view.DataContext = null;
        try
        {
            (view as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            _catalog!.ReportError(ex);
        }
    }

    private void UpdateEmptyState()
    {
        var anyEnabled = _slots.Any(slot => _catalog!.Selection.IsEnabled(slot.Id));
        var anyVisible = _slots.Any(slot => slot.IsShowing);
        WarningHost.Visibility = _slots.Any(slot => slot.Section.ShowsWarning && slot.IsShowing)
            ? Visibility.Collapsed
            : Visibility.Visible;
        AllDisabledPanel.Visibility = anyEnabled ? Visibility.Collapsed : Visibility.Visible;
        NoDataMessage.Visibility = anyEnabled && !anyVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ScrollToTop() => Dispatcher.BeginInvoke(
        () =>
        {
            if (IsVisible)
            {
                UpdateLayout();
                DetailsScrollViewer.ScrollToHome();
            }
        },
        System.Windows.Threading.DispatcherPriority.ContextIdle);

    public double VerticalOffset => DetailsScrollViewer.VerticalOffset;

    public void RestoreVerticalOffset(double offset) => Dispatcher.BeginInvoke(
        () =>
        {
            if (IsVisible)
            {
                UpdateLayout();
                DetailsScrollViewer.ScrollToVerticalOffset(offset);
            }
        },
        System.Windows.Threading.DispatcherPriority.ContextIdle);

    private void OpenPluginSettingsButton_OnClick(object sender, RoutedEventArgs e) =>
        PluginSettingsRequested?.Invoke(this, EventArgs.Empty);

    private sealed class Slot(int id, PluginSection section)
    {
        public int Id { get; } = id;
        public PluginSection Section { get; } = section;
        public FrameworkElement? View { get; set; }
        public IDisposable? Subscription { get; set; }
        public bool IsShowing => View?.Visibility == Visibility.Visible;
    }
}
