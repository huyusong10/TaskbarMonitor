using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using TaskbarMonitor.Infrastructure;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 通过 Windows Task Scheduler 2.0 原生 COM 接口（Schedule.Service）在内存中直接管理高权限静默开机自启：
/// 1. 零临时 XML 文件，彻底消除 %TEMP% 目录下的 TOCTOU 本地提权竞态；
/// 2. 零外部 schtasks.exe 子进程拉起，消除相对路径劫持与最长 8 秒同步阻塞（调用耗时通常 < 5ms）；
/// 3. 按当前用户 SID 摘要隔离计划任务名，防止多管理员账号机器互相覆盖或误删他人自启任务，同时兼容清理旧固定任务名。
/// </summary>
public static class StartupManager
{
    private const string LegacyTaskName = "TaskbarMonitor_AutoStart";
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int HResultFileNotFound = unchecked((int)0x80070002);

    internal static string BuildScopedTaskName(string userSid)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userSid));
        return $"TaskbarMonitor_AutoStart_{Convert.ToHexString(hash.AsSpan(0, 4))}";
    }

    private static (string TaskName, string UserAccount) GetCurrentUserTaskIdentity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? identity.Name;
        return (BuildScopedTaskName(sid), identity.Name);
    }

    public static bool IsEnabled()
    {
        try
        {
            var (taskName, userAccount) = GetCurrentUserTaskIdentity();
            return WithRootFolder((folderType, folder) =>
            {
                if (TaskExists(folderType, folder, taskName, out _)) return true;
                // 兼容老版本固定任务名：仅当其 XML 明确属于当前用户时才视为当前用户已启用
                return TaskExists(folderType, folder, LegacyTaskName, out string? legacyXml)
                       && !string.IsNullOrEmpty(legacyXml)
                       && legacyXml.Contains($"<UserId>{SecurityElement.Escape(userAccount)}</UserId>", StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("查询开机自启计划任务状态失败", ex);
            return false;
        }
    }

    public static bool SetEnabled(bool enable, out string error)
    {
        error = string.Empty;
        try
        {
            var (taskName, userId) = GetCurrentUserTaskIdentity();
            if (!enable)
            {
                WithRootFolder((folderType, folder) =>
                {
                    DeleteTaskIgnoreMissing(folderType, folder, taskName);
                    if (TaskExists(folderType, folder, LegacyTaskName, out string? legacyXml)
                        && !string.IsNullOrEmpty(legacyXml)
                        && legacyXml.Contains($"<UserId>{SecurityElement.Escape(userId)}</UserId>", StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteTaskIgnoreMissing(folderType, folder, LegacyTaskName);
                    }
                    return true;
                });

                AppLogger.Info("已关闭开机自启计划任务");
                return true;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                error = "无法定位当前程序路径";
                return false;
            }

            string workDir = Path.GetDirectoryName(exePath) ?? string.Empty;
            string xml = BuildTaskXml(exePath, workDir, userId);

            WithRootFolder((folderType, folder) =>
            {
                object? registered = null;
                try
                {
                    registered = folderType.InvokeMember(
                        "RegisterTask",
                        BindingFlags.InvokeMethod,
                        null,
                        folder,
                        [taskName, xml, TaskCreateOrUpdate, null, null, TaskLogonInteractiveToken, null],
                        CultureInfo.InvariantCulture);

                    // 迁移清除同用户的旧固定名任务，避免开机双启
                    if (TaskExists(folderType, folder, LegacyTaskName, out string? legacyXml)
                        && !string.IsNullOrEmpty(legacyXml)
                        && legacyXml.Contains($"<UserId>{SecurityElement.Escape(userId)}</UserId>", StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteTaskIgnoreMissing(folderType, folder, LegacyTaskName);
                    }
                    return registered is not null;
                }
                finally
                {
                    ReleaseCom(registered);
                }
            });

            AppLogger.Info($"已启用开机自启计划任务: {exePath}");
            return true;
        }
        catch (TargetInvocationException ex)
        {
            Exception inner = ex.InnerException ?? ex;
            error = inner.Message;
            AppLogger.Error("修改开机自启计划任务失败", inner);
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLogger.Error("修改开机自启计划任务失败", ex);
            return false;
        }
    }

    private static bool TaskExists(Type folderType, object folder, string name, out string? xml)
    {
        xml = null;
        object? task = null;
        try
        {
            task = folderType.InvokeMember("GetTask", BindingFlags.InvokeMethod, null, folder, [name], CultureInfo.InvariantCulture);
            if (task is null) return false;
            try
            {
                xml = task.GetType().InvokeMember("Xml", BindingFlags.GetProperty, null, task, null, CultureInfo.InvariantCulture) as string;
            }
            catch
            {
                // 读取 XML 失败时忽略
            }
            return true;
        }
        catch (TargetInvocationException ex) when (IsFileNotFound(ex.InnerException))
        {
            return false;
        }
        finally
        {
            ReleaseCom(task);
        }
    }

    private static void DeleteTaskIgnoreMissing(Type folderType, object folder, string name)
    {
        try
        {
            _ = folderType.InvokeMember("DeleteTask", BindingFlags.InvokeMethod, null, folder, [name, 0], CultureInfo.InvariantCulture);
        }
        catch (TargetInvocationException ex) when (IsFileNotFound(ex.InnerException))
        {
            // 已不存在忽略
        }
    }

    internal static string BuildTaskXml(string exePath, string workDir, string userId)
    {
        // 关键配置说明：
        // 1. DisallowStartIfOnBatteries=false & StopIfGoingOnBatteries=false：确保笔记本不插电开机也能自启且拔电不退出
        // 2. ExecutionTimeLimit=PT0S：关闭默认 72 小时自动终止限制
        // 3. Delay=PT5S：登录桌面后延后 5 秒启动，等待 Explorer 任务栏初始化完成
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>TaskbarMonitor 硬件监控任务栏常驻条</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(userId)}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(userId)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exePath)}</Command>
                  <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static T WithRootFolder<T>(Func<Type, object, T> action)
    {
        Type? serviceType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("系统未注册 Schedule.Service COM 组件");

        object? service = null;
        object? folder = null;
        try
        {
            service = Activator.CreateInstance(serviceType)
                ?? throw new InvalidOperationException("无法创建 Task Scheduler COM 实例");
            _ = serviceType.InvokeMember("Connect", BindingFlags.InvokeMethod, null, service, null, CultureInfo.InvariantCulture);
            folder = serviceType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, service, [@"\"], CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("无法获取任务计划程序根目录");
            return action(folder.GetType(), folder);
        }
        finally
        {
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    private static bool IsFileNotFound(Exception? ex) =>
        ex is FileNotFoundException || (ex is COMException com && com.HResult == HResultFileNotFound);

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { _ = Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
