using BatchStudio.App.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BatchStudio.App.ViewModels;

namespace BatchStudio.App.Views;

public partial class HistoryView : UserControl
{
    private HistoryViewModel? _vm;

    public HistoryView()
    {
        InitializeComponent();
        // the newest invoices matter most: the list always opens on the last one
        Loaded += (_, _) => { Hook(DataContext as HistoryViewModel); ScrollToEnd(); };
        Unloaded += (_, _) => Hook(null);
        DataContextChanged += (_, e) => { if (IsLoaded) { Hook(e.NewValue as HistoryViewModel); ScrollToEnd(); } };
    }

    private void Hook(HistoryViewModel? vm)
    {
        if (_vm != null) _vm.ScrollToEndRequested -= ScrollToEnd;
        _vm = vm;
        if (_vm != null) _vm.ScrollToEndRequested += ScrollToEnd;
    }

    private void ScrollToEnd()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (HistoryGrid.Items.Count == 0) return;
            HistoryGrid.UpdateLayout();
            HistoryGrid.ScrollIntoView(HistoryGrid.Items[HistoryGrid.Items.Count - 1]);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>A command picked in a row's Actions list runs at once (like the V28 sheet), then the list resets.</summary>
    private void OnActionChosen(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox box || box.SelectedItem is not ComboBoxItem { Tag: string action }) return;
        var row = box.DataContext as HistoryRow;
        box.SelectedIndex = -1;
        if (row != null && DataContext is HistoryViewModel vm) vm.RunActionCommand.Execute(new object[] { row, action });
    }

    /// <summary>Right-click: the row under the mouse is selected first (the menu acts on it).</summary>
    private void OnRowRightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<DataGridRow>(e.OriginalSource as DependencyObject) is { } row) { HistoryGrid.SelectedItem = row.Item; row.IsSelected = true; }
    }

    /// <summary>Right-click menu: the same actions as the row's Actions list.</summary>
    private void OnMenuAction(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } || HistoryGrid.SelectedItem is not HistoryRow row) return;
        if (DataContext is HistoryViewModel vm) vm.RunActionCommand.Execute(new object[] { row, action });
    }

    private void OnCenterHeaderLoaded(object sender, RoutedEventArgs e)
    {
        var h = FindParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(sender as DependencyObject);
        if (h != null) h.HorizontalContentAlignment = HorizontalAlignment.Center;
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<ComboBox>(d) != null) return;
        if (DataContext is HistoryViewModel vm && vm.Selected != null) vm.OpenInvoiceCommand.Execute(vm.Selected);
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    /// <summary>0.53.0: right-click › Go To Supplier / Go To Client - that page with the company selected.</summary>
    private void OnGoToParty(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not HistoryRow row) return;
        var main = (System.Windows.Application.Current.MainWindow?.DataContext as BatchStudio.App.ViewModels.MainViewModel);
        main?.GoToParty(row.PartyType, row.Name);
    }

    /// <summary>The menu item says Supplier or Client, after the row it was opened on.</summary>
    private void OnGoToLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || HistoryGrid.SelectedItem is not HistoryRow row) return;
        item.Header = Loc.T(string.Equals(row.PartyType?.Trim(), "CLIENTS", StringComparison.OrdinalIgnoreCase) ? "Act.GoToClient" : "Act.GoToSupplier");
    }
}
