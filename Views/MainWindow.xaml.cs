using System.ComponentModel;
using System.Windows;
using FFXIVSimpleLauncher.ViewModels;

namespace FFXIVSimpleLauncher.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is MainViewModel { IsInjecting: true } &&
            MessageBox.Show(
                this,
                "Dalamud 還在注入遊戲，現在關閉啟動器，這次遊戲就不會有 Dalamud。\n\n確定要關閉嗎？",
                "Dalamud 注入中",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }
}
