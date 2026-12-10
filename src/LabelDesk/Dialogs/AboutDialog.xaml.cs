using System.Windows;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        SettingsFileText.Text = AppSettingsService.SettingsFilePath;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
