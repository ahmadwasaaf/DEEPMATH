using System.Windows;
using BatchStudio.App.Services;
using System.Windows.Controls;
using BatchStudio.App.ViewModels;

namespace BatchStudio.App.Views;

public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();

    /// <summary>Column titles centred (the Fluent header style kept).</summary>
    private void OnCenterHeaderLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        System.Windows.DependencyObject? d = sender as System.Windows.DependencyObject;
        while (d != null && d is not System.Windows.Controls.Primitives.DataGridColumnHeader) d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        if (d is System.Windows.Controls.Primitives.DataGridColumnHeader h) h.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center;
    }

    /// <summary>A command picked in a row's Actions list runs at once (like INVOICE HISTORY), then the list resets.</summary>
    private void OnActionChosen(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox box || box.SelectedItem is not ComboBoxItem { Tag: string action }) return;
        var row = box.DataContext;
        box.SelectedIndex = -1;
        if (row == null || DataContext is not DashboardViewModel vm) return;
        var cmd = action == "report" ? vm.ViewReportCommand : (System.Windows.Input.ICommand)vm.ExportReportCommand;
        if (cmd.CanExecute(row)) cmd.Execute(row);
    }

    /// <summary>Right-click: the row under the mouse is selected first (the menu acts on it).</summary>
    private void OnRowRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        System.Windows.DependencyObject? d = e.OriginalSource as System.Windows.DependencyObject;
        while (d != null && d is not DataGridRow)
            d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : System.Windows.LogicalTreeHelper.GetParent(d);
        if (d is DataGridRow row) { RankGrid.SelectedItem = row.Item; row.IsSelected = true; }
    }

    /// <summary>Right-click menu: View Report / Export Report for the selected row.</summary>
    private void OnMenuAction(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } || RankGrid.SelectedItem is not { } row || DataContext is not DashboardViewModel vm) return;
        var cmd = action == "report" ? vm.ViewReportCommand : (System.Windows.Input.ICommand)vm.ExportReportCommand;
        if (cmd.CanExecute(row)) cmd.Execute(row);
    }

    /// <summary>0.53.0: right-click › Go To Supplier / Go To Client - that page with the company selected.</summary>
    private void OnGoToParty(object sender, RoutedEventArgs e)
    {
        if (RankGrid.SelectedItem is not BatchStudio.App.ViewModels.RankItem row) return;
        var main = (System.Windows.Application.Current.MainWindow?.DataContext as BatchStudio.App.ViewModels.MainViewModel);
        main?.GoToParty(row.Type, row.Name);
    }

    /// <summary>The menu item says Supplier or Client, after the row it was opened on.</summary>
    private void OnGoToLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || RankGrid.SelectedItem is not BatchStudio.App.ViewModels.RankItem row) return;
        item.Header = Loc.T(string.Equals(row.Type?.Trim(), "CLIENTS", StringComparison.OrdinalIgnoreCase) ? "Act.GoToClient" : "Act.GoToSupplier");
    }
}
