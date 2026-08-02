using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodeContextEngine;

/// <summary>Opens the operating system's folder dialog for the local dashboard host.</summary>
public sealed class NativeFolderPicker
{
    public async Task<string?> PickAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsMacOS())
        {
            return await RunAsync("osascript", ["-e", "POSIX path of (choose folder with prompt \"Select the repository to index\")"], cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            const string script = "Add-Type -AssemblyName System.Windows.Forms; $dialog = New-Object System.Windows.Forms.FolderBrowserDialog; $dialog.Description = 'Select the repository to index'; if ($dialog.ShowDialog() -eq 'OK') { [Console]::Write($dialog.SelectedPath) }";
            return await RunAsync("powershell", ["-NoProfile", "-NonInteractive", "-Command", script], cancellationToken);
        }

        if (OperatingSystem.IsLinux())
        {
            return await RunAsync("zenity", ["--file-selection", "--directory", "--title=Select the repository to index"], cancellationToken);
        }

        throw new PlatformNotSupportedException($"A native folder picker is not available on {RuntimeInformation.OSDescription}.");
    }

    private static async Task<string?> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
            foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
            if (!process.Start()) throw new InvalidOperationException("The native folder picker could not be started.");
            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("No native folder picker is available on this machine.", exception);
        }
    }
}
