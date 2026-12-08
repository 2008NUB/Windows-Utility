using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Settings;
using CloudFileRefresher.ViewModels;

namespace CloudFileRefresher;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _closeWhenIdle;

    public MainWindow()
    {
        InitializeComponent();

        // Fit smaller (or high-DPI) screens.
        Rect area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 40);
        Height = Math.Min(Height, area.Height - 40);

        _viewModel = new MainViewModel(new SettingsStore(), new WindowsCloudFileApi());
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DataContext = _viewModel;
    }

    private IEnumerable<FileItem> HighlightedItems => FilesGrid.SelectedItems.OfType<FileItem>();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsBusy) && !_viewModel.IsBusy && _closeWhenIdle)
            Dispatcher.InvokeAsync(Close);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_viewModel.IsBusy)
        {
            e.Cancel = true;
            if (_closeWhenIdle) return;
            if (!Dialogs.Confirm("Files are still being processed.\n\nStop and close? Files in progress are left in a safe state first."))
                return;
            _closeWhenIdle = true;
            _viewModel.Cancel();
            return;
        }

        _viewModel.SaveSettings();
    }

    private void Row_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { Item: FileItem item } && !IsInsideCheckBox(e.OriginalSource as DependencyObject))
            MainViewModel.ShowInExplorer(item.FullPath);
    }

    private static bool IsInsideCheckBox(DependencyObject? element)
    {
        for (var current = element; current is not null and not DataGridRow;
             current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is CheckBox) return true;
        }
        return false;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (HighlightedItems.FirstOrDefault() is { } item) MainViewModel.ShowInExplorer(item.FullPath);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        string text = string.Join(Environment.NewLine, HighlightedItems.Select(i => i.FullPath));
        if (text.Length > 0) Clipboard.SetText(text);
    }

    private void TickHighlighted_Click(object sender, RoutedEventArgs e) => SetTicks(true);

    private void UntickHighlighted_Click(object sender, RoutedEventArgs e) => SetTicks(false);

    private void SetTicks(bool value)
    {
        if (_viewModel.IsBusy) return;
        foreach (FileItem item in HighlightedItems) item.IsSelected = value;
    }
}
