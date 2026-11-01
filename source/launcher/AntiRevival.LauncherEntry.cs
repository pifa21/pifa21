using System;
using System.Windows;

namespace AntiRevival.Launcher;

/// <summary>
/// The app library's entry point, called by the launcher exe (contract <see cref="RuntimeStore.StubApi"/>): merges the
/// launcher theme into the application's resources and creates the main window for the runtime in
/// <paramref name="runtimeRoot"/>.
/// </summary>
public static class LauncherEntry
{
    private static readonly Uri ThemeUri = new("/AntiRevival.Launcher.App;component/AntiRevival.Theme.xaml", UriKind.Relative);
    internal static readonly Uri LightThemeUri = new("/AntiRevival.Launcher.App;component/AntiRevival.Theme.Light.xaml", UriKind.Relative);

    public static Window CreateMainWindow(string runtimeRoot)
    {
        Application application = Application.Current;
        if (!application.Resources.MergedDictionaries.Any(dictionary => dictionary.Source == ThemeUri))
            application.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeUri });
        return new MainWindow(runtimeRoot);
    }
}
