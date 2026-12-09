using System;
using System.Windows;
using System.Windows.Threading;

namespace LabelDesk;

public partial class App : Application
{
    public static bool IsLightTheme { get; private set; }

    public App()
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
    }

    public static void ApplyTheme(bool useLight)
    {
        IsLightTheme = useLight;
        if (Current?.Resources?.MergedDictionaries is not { Count: > 0 } dicts)
            return;

        string uri = useLight ? "Themes/LightPalette.xaml" : "Themes/DarkPalette.xaml";
        var newPalette = new ResourceDictionary
        {
            Source = new Uri(uri, UriKind.Relative)
        };
        dicts[0] = newPalette;
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"Đã xảy ra lỗi không mong muốn:\n\n{e.Exception.Message}",
            "LabelDesk - Lỗi",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            MessageBox.Show(
                $"Lỗi nghiêm trọng:\n\n{ex.Message}",
                "LabelDesk - Lỗi hệ thống",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }
}
