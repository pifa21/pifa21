using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace AntiRevival.Launcher;

/// <summary>
/// The launcher exe. It only prepares a runtime (<see cref="SingleFileBootstrap"/>) and opens the main window from that
/// runtime's app library (launcher\AntiRevival.Launcher.App.dll), so the updater can change the launcher's windows,
/// services and data without replacing this exe.
/// </summary>
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        AppPaths.MigrateLegacyData();
        BootstrapWindow bootstrap = new();
        MainWindow = bootstrap;
        bootstrap.Show();
        try
        {
            Version? bundled = SingleFileBootstrap.BundledVersion();
            if (Environment.ProcessPath is { } exe) RuntimeStore.WriteLauncherLocation(exe, bundled);
            string runtimeRoot = await SingleFileBootstrap.PrepareAsync(new Progress<string>(bootstrap.Report), CancellationToken.None);
            Window window = CreateMainWindow(runtimeRoot);
            SingleFileBootstrap.Log($"Started runtime {RuntimeStore.ReadVersion(runtimeRoot)?.Version.ToString() ?? "(unversioned)"} from {runtimeRoot}.");
            MainWindow = window;
            window.Show();
            bootstrap.Close();
            if (args.Args.Any(argument => string.Equals(argument, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
                await Dispatcher.InvokeAsync(Shutdown);
        }
        catch (Exception error)
        {
            string logPath = Path.Combine(AppPaths.BootstrapLogs, "bootstrap.log");
            SingleFileBootstrap.Log(error.ToString());
            bootstrap.Close();
            MessageBox.Show($"Anti Revival could not prepare the bundled runtime. No service was started.\n\n{error.Message}\n\nDetails: {logPath}",
                "Anti Revival — Bootstrap Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static Window CreateMainWindow(string runtimeRoot)
    {
        string library = RuntimeStore.FileIn(runtimeRoot, RuntimeStore.AppLibraryPath);
        if (!File.Exists(library)) throw new FileNotFoundException("The runtime has no launcher app library.", library);
        Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(library);
        MethodInfo create = assembly.GetType(RuntimeStore.EntryTypeName, throwOnError: true)!
            .GetMethod("CreateMainWindow", BindingFlags.Public | BindingFlags.Static, [typeof(string)])
            ?? throw new MissingMethodException(RuntimeStore.EntryTypeName, "CreateMainWindow");
        try
        {
            return (Window)create.Invoke(null, [runtimeRoot])!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
