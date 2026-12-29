using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using TaskbarMonitor.Infrastructure;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 通过 Windows 任务计划程序管理高权限静默开机自启。
/// 直接写注册表 Run 键启动 requireAdministrator 程序会被 UAC 拦截，计划任务可无弹窗静默提权。
/// </summary>
public static class StartupManager
{
    private const string TaskName = "TaskbarMonitor_AutoStart";

    public static bool IsEnabled()
    {
        return RunSchtasks($"/Query /TN \"{TaskName}\"", timeoutMs: 3000, out _);
    }

    public static bool SetEnabled(bool enable, out string error)
    {
        error = string.Empty;
        try
        {
            if (!enable)
            {
                bool deleted = RunSchtasks($"/Delete /TN \"{TaskName}\" /F", timeoutMs: 5000, out error);
                if (deleted) AppLogger.Info("已关闭开机自启计划任务");
                return deleted;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                error = "无法定位当前程序路径";
                return false;
            }

            string workDir = Path.GetDirectoryName(exePath) ?? string.Empty;
            string userId;
            using (var identity = WindowsIdentity.GetCurrent())
            {
                userId = identity.Name;
            }

            // 关键配置说明：
            // 1. DisallowStartIfOnBatteries=false & StopIfGoingOnBatteries=false：确保笔记本不插电开机也能自启且拔电不退出
            // 2. ExecutionTimeLimit=PT0S：关闭默认 72 小时自动终止限制
            // 3. Delay=PT5S：登录桌面后延后 5 秒启动，等待 Explorer 任务栏初始化完成
            string xml = $"""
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

            string tempXml = Path.Combine(Path.GetTempPath(), $"TaskbarMonitor_{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                bool created = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F", timeoutMs: 5000, out error);
                if (created) AppLogger.Info($"已启用开机自启计划任务: {exePath}");
                return created;
            }
            finally
            {
                try { File.Delete(tempXml); } catch { }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            AppLogger.Error("修改开机自启计划任务失败", ex);
            return false;
        }
    }

    private static bool RunSchtasks(string args, int timeoutMs, out string error)
    {
        error = string.Empty;
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "无法启动 schtasks.exe";
                return false;
            }

            // 并发消费标准输出与错误流，防止输出超过 4KB 管道缓冲区引发子进程死锁
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                error = $"schtasks 执行超时 ({timeoutMs}ms)";
                return false;
            }

            string stderr = stderrTask.Wait(1000) ? stderrTask.Result : string.Empty;
            _ = stdoutTask.Wait(500);

            if (proc.ExitCode != 0)
            {
                error = string.IsNullOrWhiteSpace(stderr) ? $"退出码 {proc.ExitCode}" : stderr.Trim();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
