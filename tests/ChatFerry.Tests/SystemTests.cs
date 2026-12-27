using System;
using System.IO;
using ChatFerry.Core.Autostart;
using ChatFerry.Core.Settings;

namespace ChatFerry.Tests;

/// <summary>Tests for the settings store and the registry-based autostart manager.</summary>
internal static class SystemTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("Settings: save → load round-trips every field", SettingsRoundTrip);
        runner.Add("Settings: a missing file yields defaults", SettingsMissing);
        runner.Add("Settings: a corrupt file yields defaults instead of throwing", SettingsCorrupt);
        runner.Add("Settings: Normalize clamps limits and trims endpoints", SettingsNormalize);
        runner.Add("Autostart: the command line is quoted and carries --minimized", AutoStartCommandLine);
        runner.Add("Autostart: an explicit exe path is used verbatim", AutoStartExplicitPath);
        runner.Add("Autostart: enable → read back → disable round-trips through the registry", AutoStartRegistryRoundTrip);
    }

    // ------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------

    private static string NewTempDir()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "tmp-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SettingsRoundTrip()
    {
        var dir = NewTempDir();

        try
        {
            var store = new SettingsStore(dir);
            var original = new AppSettings
            {
                AutoStart = true,
                StartMinimized = false,
                MinimizeToTrayOnClose = false,
                QQOneBotBaseUrl = "http://127.0.0.1:3001",
                QQOneBotAccessToken = "token-abc",
                WeChatBridgeBaseUrl = "http://127.0.0.1:10090",
                UseMockBridge = true,
                InheritSelfIdentity = false,
                ForwardTitle = "我的标题",
                MessageFetchLimit = 250,
                ConfirmBeforeSend = false,
                DefaultTargetApp = Core.Models.AppKind.WeChat,
            };

            Check.True(store.Save(original), $"save must succeed: {store.LastError}");
            Check.True(File.Exists(store.SettingsPath), "the settings file was created");

            var loaded = store.Load();

            Check.Equal(true, loaded.AutoStart, "AutoStart");
            Check.Equal(false, loaded.StartMinimized, "StartMinimized");
            Check.Equal(false, loaded.MinimizeToTrayOnClose, "MinimizeToTrayOnClose");
            Check.Equal("http://127.0.0.1:3001", loaded.QQOneBotBaseUrl, "QQOneBotBaseUrl");
            Check.Equal("token-abc", loaded.QQOneBotAccessToken, "QQOneBotAccessToken");
            Check.Equal("http://127.0.0.1:10090", loaded.WeChatBridgeBaseUrl, "WeChatBridgeBaseUrl");
            Check.Equal(true, loaded.UseMockBridge, "UseMockBridge");
            Check.Equal(false, loaded.InheritSelfIdentity, "InheritSelfIdentity");
            Check.Equal("我的标题", loaded.ForwardTitle, "ForwardTitle");
            Check.Equal(250, loaded.MessageFetchLimit, "MessageFetchLimit");
            Check.Equal(false, loaded.ConfirmBeforeSend, "ConfirmBeforeSend");
            Check.Equal(Core.Models.AppKind.WeChat, loaded.DefaultTargetApp, "DefaultTargetApp");

            // The enum is written as a readable name, not a number.
            var json = File.ReadAllText(store.SettingsPath);
            Check.Contains(json, "\"WeChat\"", "enums are stored by name");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static void SettingsMissing()
    {
        var dir = NewTempDir();

        try
        {
            var store = new SettingsStore(dir);
            Check.False(File.Exists(store.SettingsPath), "no file to start with");

            var loaded = store.Load();
            Check.Equal(false, loaded.AutoStart, "default AutoStart is off");
            Check.Equal(true, loaded.StartMinimized, "default StartMinimized is on");
            Check.Equal(true, loaded.InheritSelfIdentity, "default InheritSelfIdentity is on");
            Check.Equal("", store.LastError, "a missing file is not an error");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static void SettingsCorrupt()
    {
        var dir = NewTempDir();

        try
        {
            var store = new SettingsStore(dir);
            File.WriteAllText(store.SettingsPath, "{ this is not json ");

            // The app must still start with a broken config rather than refusing to run.
            var loaded = store.Load();
            Check.Equal(false, loaded.AutoStart, "falls back to defaults");
            Check.True(store.LastError.Length > 0, "the problem is recorded for the user");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static void SettingsNormalize()
    {
        var settings = new AppSettings
        {
            MessageFetchLimit = 999_999,
            QQOneBotBaseUrl = "  http://127.0.0.1:3000///  ",
            WeChatBridgeBaseUrl = "",
            QQOneBotAccessToken = "  token  ",
            ForwardTitle = "  标题  ",
        };

        settings.Normalize();

        Check.Equal(2000, settings.MessageFetchLimit, "the limit is clamped to the maximum");
        Check.Equal("http://127.0.0.1:3000", settings.QQOneBotBaseUrl, "the endpoint is trimmed of spaces and slashes");
        Check.Equal("http://127.0.0.1:10089", settings.WeChatBridgeBaseUrl, "an empty endpoint falls back to the default");
        Check.Equal("token", settings.QQOneBotAccessToken, "the token is trimmed");
        Check.Equal("标题", settings.ForwardTitle, "the title is trimmed");

        settings.MessageFetchLimit = 1;
        settings.Normalize();
        Check.Equal(10, settings.MessageFetchLimit, "the limit is clamped to the minimum");
    }

    // ------------------------------------------------------------------
    // Autostart
    // ------------------------------------------------------------------

    private static void AutoStartCommandLine()
    {
        var command = AutoStartManager.BuildCommandLine(@"C:\Apps\ChatFerry\ChatFerry.exe");

        Check.Equal("\"C:\\Apps\\ChatFerry\\ChatFerry.exe\" --minimized", command, "quoted exe plus the minimized switch");

        var withoutFlag = AutoStartManager.BuildCommandLine(@"C:\Apps\ChatFerry\ChatFerry.exe", "");
        Check.Equal("\"C:\\Apps\\ChatFerry\\ChatFerry.exe\"", withoutFlag, "no trailing switch when not minimized");
    }

    private static void AutoStartExplicitPath()
    {
        var (fileName, prefix) = AutoStartManager.ResolveLauncher(@"C:\Apps\ChatFerry\ChatFerry.exe");

        Check.Equal("C:\\Apps\\ChatFerry\\ChatFerry.exe", fileName, "an explicit path is used as the launcher");
        Check.Equal("", prefix, "no prefix arguments for a normal exe");
    }

    private static void AutoStartRegistryRoundTrip()
    {
        // Preserve whatever the user already had, so running the tests has no lasting side effect.
        var previous = AutoStartManager.CurrentCommand();
        var wasEnabled = AutoStartManager.IsEnabled();

        try
        {
            var disabled = AutoStartManager.Disable();
            Check.True(disabled.Ok, $"disable must succeed: {disabled.Error}");
            Check.False(AutoStartManager.IsEnabled(), "the Run value is gone after disable");
            Check.True(AutoStartManager.CurrentCommand() is null, "no command remains");

            var enabled = AutoStartManager.Set(true, minimized: true, @"C:\Apps\ChatFerry\ChatFerry.exe");
            Check.True(enabled.Ok, $"enable must succeed: {enabled.Error}");
            Check.True(AutoStartManager.IsEnabled(), "the Run value exists after enable");

            var command = AutoStartManager.CurrentCommand();
            Check.Equal("\"C:\\Apps\\ChatFerry\\ChatFerry.exe\" --minimized", command, "the registered command is exactly what we built");

            var off = AutoStartManager.Set(false);
            Check.True(off.Ok, $"disable must succeed: {off.Error}");
            Check.False(AutoStartManager.IsEnabled(), "the Run value is gone again");
        }
        finally
        {
            // Restore the prior state no matter what happened above.
            if (wasEnabled && previous is not null)
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    AutoStartManager.RunKeyPath,
                    writable: true);
                key?.SetValue(AutoStartManager.ValueName, previous, Microsoft.Win32.RegistryValueKind.String);
            }
            else
            {
                AutoStartManager.Disable();
            }
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup only.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup only.
        }
    }
}
