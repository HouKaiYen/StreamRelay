using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace StreamRelay;

internal readonly record struct BootTaskStatus(bool IsEnabled, bool IsRunning, IPEndPoint? Endpoint, int LastResult);

internal static class BootStartup
{
    public const string EnableArgument = "--enable-boot-startup";
    public const string DisableArgument = "--disable-boot-startup";
    public const string StopArgument = "--stop-boot-relay";
    public const string TrayLoginArgument = "--tray";

    private const string TaskName = "StreamRelay";
    private const string FirewallRuleName = "StreamRelay Boot - managed RTSP (9efba1bb)";
    private const string LoginRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string TrayLoginName = "StreamRelayTray";
    private const int MaxRunCommandLength = 260;
    // 此雜湊對應 Publish-Portable.ps1 指定版本的官方 mediamtx.exe。
    private const string EngineHash = "18EA5E8DDBE561C99262679ACD03FAAB4A284713BDA6E8A21319FC1B57F9765E";
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonServiceAccount = 5;
    private const int TaskStateRunning = 4;
    private const string EndpointDescriptionPrefix = "RTSP ";
    private const string LocalServiceSid = "S-1-5-19";
    private const string TaskPermissions = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "StreamRelay Boot");
    public static string ConfigurationPath { get; } = Path.Combine(InstallDirectory, "relay.yml");

    public static BootTaskStatus ReadStatus()
    {
        dynamic? task = GetTask(OpenTaskFolder());
        if (task is null)
            return default;

        string description = (string?)task.Definition.RegistrationInfo.Description ?? string.Empty;
        return new BootTaskStatus((bool)task.Enabled, (int)task.State == TaskStateRunning,
            ReadEndpoint(description), (int)task.LastTaskResult);
    }

    private static IPEndPoint? ReadEndpoint(string description)
        => description.StartsWith(EndpointDescriptionPrefix, StringComparison.Ordinal)
            && IPEndPoint.TryParse(description.AsSpan(EndpointDescriptionPrefix.Length), out IPEndPoint? endpoint)
            ? endpoint : null;

    public static Task SetEnabledAsync(bool enabled) =>
        RunElevatedAsync(enabled ? EnableArgument : DisableArgument);

    public static Task StopRelayAsync() => RunElevatedAsync(StopArgument);

    private static async Task RunElevatedAsync(string argument)
    {
        ProcessStartInfo startInfo = new(Environment.ProcessPath!)
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = true,
            Verb = "runas",
        };
        startInfo.ArgumentList.Add(argument);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("無法啟動管理員設定程序。");
        await process.WaitForExitAsync();
        switch (process.ExitCode)
        {
            case 0:
                return;
            case 2:
                throw new InvalidOperationException("無法讀取設定。請使用同一個 Windows 管理員帳戶開啟 StreamRelay 並授權。");
            case 3:
                throw new InvalidOperationException("找不到受支援的 MediaMTX，請重新解壓縮官方可攜版。");
            case 4:
                throw new InvalidOperationException("無法設定開機防火牆規則，請確認播放器 IP 及 Windows 防火牆服務。");
            default:
                if (argument == StopArgument)
                    throw new InvalidOperationException("無法停止開機轉發，請確認工作排程器可用。");
                throw new InvalidOperationException("無法更新開機排程，請確認已授與管理員權限且工作排程器可用。");
        }
    }

    public static int RunElevated(string argument)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return 1;

        try
        {
            dynamic folder = OpenTaskFolder();
            switch (argument)
            {
                case EnableArgument:
                    return Install(folder);
                case DisableArgument:
                    return Uninstall(folder);
                case StopArgument:
                    dynamic? task = GetTask(folder);
                    if (task is not null && (int)task.State == TaskStateRunning)
                        task.Stop(0);
                    return 0;
                default:
                    return 1;
            }
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static int Install(dynamic folder)
    {
        RelaySettings? settings;
        try
        {
            settings = RelaySettings.Load();
            if (settings is null)
                return 2;
            settings.Validate();
            ValidateFirewallClient(settings.FirewallClientIp);
        }
        catch (Exception)
        {
            return 2;
        }

        string source = Path.Combine(AppContext.BaseDirectory, "MediaMTX", "mediamtx.exe");
        if (!File.Exists(source))
            return 3;

        // 在固定且受保護的目錄安裝，避免開機排程讀取可攜版路徑中的檔案。
        DirectoryInfo directory = new(InstallDirectory);
        EnsureProtectedDirectory(directory);
        string executable = Path.Combine(directory.FullName, "mediamtx.exe");
        string config = ConfigurationPath;
        string stagedExecutable = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        string stagedConfig = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (FileStream original = File.OpenRead(source))
            using (FileStream destination = new(stagedExecutable, FileMode.CreateNew, FileAccess.Write))
                original.CopyTo(destination);

            using (FileStream binary = File.OpenRead(stagedExecutable))
            {
                if (Convert.ToHexString(SHA256.HashData(binary)) != EngineHash)
                    return 3;
            }

            dynamic? existing = GetTask(folder);
            if (existing is not null && (bool)existing.Enabled)
                return 0;

            existing?.Stop(0);
            File.WriteAllText(stagedConfig, CreateMediaMtxConfig(settings));

            try
            {
                File.Move(stagedExecutable, executable, overwrite: true);
                File.Move(stagedConfig, config, overwrite: true);
                string account = new SecurityIdentifier(LocalServiceSid).Translate(typeof(NTAccount)).Value;
                if (!string.IsNullOrEmpty(settings.FirewallClientIp))
                {
                    try
                    {
                        File.WriteAllText(FirewallMarker, "");
                        FirewallPolicy().Rules.Add(CreateFirewallRule(settings, executable));
                    }
                    catch
                    {
                        File.Delete(FirewallMarker);
                        File.Delete(config);
                        File.Delete(executable);
                        return 4;
                    }
                }
                folder.RegisterTask(TaskName, CreateTaskXml(executable, config, settings.Address), TaskCreateOrUpdate,
                    account, null, TaskLogonServiceAccount, TaskPermissions);
            }
            catch
            {
                RemoveManagedFirewallRule();
                File.Delete(config);
                File.Delete(executable);
                throw;
            }

            return 0;
        }
        finally
        {
            File.Delete(stagedConfig);
            File.Delete(stagedExecutable);
        }
    }

    private static int Uninstall(dynamic folder)
    {
        RejectReparsePoint(new DirectoryInfo(InstallDirectory));
        RemoveManagedFirewallRule();
        dynamic? task = GetTask(folder);
        if (task is not null)
        {
            task.Enabled = false;
            task.Stop(0);
            folder.DeleteTask(TaskName, 0);
        }

        DirectoryInfo directory = new(InstallDirectory);
        if (directory.Exists)
        {
            RejectReparsePoint(directory);
            File.Delete(ConfigurationPath);
            File.Delete(Path.Combine(directory.FullName, "mediamtx.exe"));
            if (!directory.EnumerateFileSystemInfos().Any())
                directory.Delete();
        }

        return 0;
    }

    private static string FirewallMarker => Path.Combine(InstallDirectory, "managed-firewall");

    internal static void ValidateFirewallClient(string client)
    {
        if (string.IsNullOrEmpty(client))
            return;
        if (!IPAddress.TryParse(client, out IPAddress? ip) || client.Contains('%')
            || (!client.Contains(':') && ip.ToString() != client)
            || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            throw new InvalidOperationException("請填入單一播放器來源 IP，或留白以沿用現有防火牆設定。");
    }

    private static dynamic FirewallPolicy() =>
        Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;

    internal static object CreateFirewallRule(RelaySettings settings, string executable)
    {
        ValidateFirewallClient(settings.FirewallClientIp);
        string remote = IPAddress.Parse(settings.FirewallClientIp).ToString();
        dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true)!)!;
        rule.Name = FirewallRuleName;
        rule.ApplicationName = executable;
        rule.Protocol = (int)System.Net.Sockets.ProtocolType.Tcp;
        rule.LocalPorts = settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        rule.LocalAddresses = settings.Ip;
        rule.RemoteAddresses = remote;
        rule.Direction = 1; // NET_FW_RULE_DIR_IN
        rule.Action = 1; // NET_FW_ACTION_ALLOW
        rule.EdgeTraversal = false;
        rule.Enabled = true;
        return rule;
    }

    private static void RemoveManagedFirewallRule()
    {
        if (!File.Exists(FirewallMarker))
            return;
        FirewallPolicy().Rules.Remove(FirewallRuleName);
        File.Delete(FirewallMarker);
    }

    private static void EnsureProtectedDirectory(DirectoryInfo directory)
    {
        RejectReparsePoint(directory);
        DirectorySecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(admins);
        AddAccess(admins, FileSystemRights.FullControl);
        AddAccess(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        AddAccess(new SecurityIdentifier(LocalServiceSid), FileSystemRights.ReadAndExecute);

        if (directory.Exists)
            directory.SetAccessControl(security);
        else
            directory.Create(security);

        void AddAccess(SecurityIdentifier sid, FileSystemRights rights)
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }
    }

    private static void RejectReparsePoint(DirectoryInfo directory)
    {
        if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("開機元件目錄不能是重新解析點。");
    }

    private static dynamic OpenTaskFolder()
    {
        Type schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(schedulerType)!;
        service.Connect();
        return service.GetFolder(@"\");
    }

    private static dynamic? GetTask(dynamic folder)
    {
        try
        {
            return folder.GetTask(TaskName);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (COMException ex) when (ex.HResult == FileNotFound)
        {
            return null;
        }
    }

    internal static string CreateMediaMtxConfig(RelaySettings settings)
    {
        return JsonSerializer.Serialize(new
        {
            rtsp = true,
            rtspAddress = settings.Address,
            rtspTransports = new[] { "tcp" },
            rtmp = false,
            hls = false,
            webrtc = false,
            srt = false,
            moq = false,
            authInternalUsers = new[]
            {
                new
                {
                    user = RelaySettings.HashCredential(settings.Username),
                    pass = RelaySettings.HashCredential(settings.Password),
                    permissions = new[] { new { action = "read" } },
                },
            },
            pathDefaults = new { sourceOnDemand = true },
            paths = settings.Streams.ToDictionary(stream => stream.Path, stream => new { source = stream.Source }),
        });
    }

    internal static string CreateTaskXml(string engine, string config, string address)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement task = new(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", EndpointDescriptionPrefix + address)),
            new XElement(ns + "Triggers",
                new XElement(ns + "BootTrigger", new XElement(ns + "Delay", "PT30S"))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "Relay"),
                    new XElement(ns + "UserId", LocalServiceSid),
                    new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "RestartOnFailure",
                    new XElement(ns + "Interval", "PT1M"), new XElement(ns + "Count", "10"))),
            new XElement(ns + "Actions", new XAttribute("Context", "Relay"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", engine),
                    new XElement(ns + "Arguments", $"\"{config}\""),
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(engine)))));
        return task.ToString(SaveOptions.DisableFormatting);
    }

    public static void RemoveLegacyLoginEntry()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LoginRunKey, writable: true);
            if (key?.GetValue(TaskName) is string command
                && command.EndsWith("StreamRelay.exe\" --startup", StringComparison.OrdinalIgnoreCase))
            {
                key.DeleteValue(TaskName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // 舊版登入項目可能受 Windows 帳戶原則管理。
        }
    }

    public static bool TrySetTrayLoginEntry(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                using RegistryKey? login = Registry.CurrentUser.OpenSubKey(LoginRunKey, writable: true);
                login?.DeleteValue(TrayLoginName, throwOnMissingValue: false);
                return true;
            }

            string command = $"\"{Environment.ProcessPath}\" {TrayLoginArgument}";
            if (command.Length > MaxRunCommandLength)
                return false;

            using RegistryKey key = Registry.CurrentUser.CreateSubKey(LoginRunKey);
            if (key.GetValue(TrayLoginName) is not string current || current != command)
                key.SetValue(TrayLoginName, command, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }
}
