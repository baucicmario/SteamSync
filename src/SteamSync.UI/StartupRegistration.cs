using System;
using System.IO;
using Microsoft.Win32;

namespace SteamSync.UI;

public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PreferencesKeyPath = @"Software\SteamSync";
    private const string ValueName = "SteamSync";
    private const string StartupEnabledValueName = "StartupEnabled";
    private const string ExecutableFileName = "SteamSync.UI.exe";
    private const string TrayArgument = "--tray";

    public static bool Initialize()
    {
        string? processPath = Environment.ProcessPath;
        if (!IsAppExecutable(processPath))
            return false;

        string expectedCommand = Command(processPath!);

        using RegistryKey? readPrefKey = Registry.CurrentUser.OpenSubKey(PreferencesKeyPath, writable: false);
        bool initialized = readPrefKey?.GetValue(StartupEnabledValueName) is not null;

        using RegistryKey? readRunKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        object? existingRun = readRunKey is not null ? ReadRunValue(readRunKey) : null;
        bool isRegistered = readRunKey is not null && IsOwnCommand(readRunKey, existingRun, expectedCommand);

        if (ShouldRegister(initialized, existingRun is not null, Program.IsTrayLaunch(Environment.GetCommandLineArgs())))
        {
            SetEnabled(true);
            return true;
        }

        if (!initialized && isRegistered)
            WritePreference(enabled: true);

        return isRegistered;
    }

    public static bool ShouldRegister(bool initialized, bool entryExists, bool trayLaunch) =>
        !initialized && !entryExists && !trayLaunch;

    public static void SetEnabled(bool enabled)
    {
        string? processPath = Environment.ProcessPath;
        string? expectedCommand = IsAppExecutable(processPath) ? Command(processPath!) : null;
        if (enabled && expectedCommand is null)
            throw new InvalidOperationException($"Startup registration requires running {ExecutableFileName}.");

        using RegistryKey? runKey = enabled
            ? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                ?? throw new InvalidOperationException($"Failed to open registry key HKCU\\{RunKeyPath}.")
            : Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);

        object? existing = runKey is not null ? ReadRunValue(runKey) : null;
        if (existing is not null && (expectedCommand is null || !IsOwnCommand(runKey!, existing, expectedCommand)))
            throw new InvalidOperationException("Existing SteamSync startup entry belongs to a different command.");

        WritePreference(enabled);

        if (enabled)
        {
            if (existing is null)
                runKey!.SetValue(ValueName, expectedCommand!, RegistryValueKind.String);
        }
        else if (existing is not null)
        {
            runKey!.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    public static string Command(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string trimmed = path.Trim();
        if (trimmed.Contains('"') || trimmed.Contains('\0') || trimmed.Contains('\r') || trimmed.Contains('\n'))
            throw new ArgumentException("Executable path cannot contain quotes or control characters.", nameof(path));

        return $"\"{trimmed}\" {TrayArgument}";
    }

    private static object? ReadRunValue(RegistryKey runKey) =>
        runKey.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

    private static bool IsAppExecutable(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && string.Equals(Path.GetFileName(path), ExecutableFileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsOwnCommand(RegistryKey runKey, object? existingValue, string expectedCommand) =>
        existingValue is string existingCommand
        && runKey.GetValueKind(ValueName) == RegistryValueKind.String
        && string.Equals(existingCommand, expectedCommand, StringComparison.OrdinalIgnoreCase);

    private static void WritePreference(bool enabled)
    {
        using RegistryKey prefKey = Registry.CurrentUser.CreateSubKey(PreferencesKeyPath, writable: true)
            ?? throw new InvalidOperationException($"Failed to open registry key HKCU\\{PreferencesKeyPath}.");

        prefKey.SetValue(StartupEnabledValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
    }
}
