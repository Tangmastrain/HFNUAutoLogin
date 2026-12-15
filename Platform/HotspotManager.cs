using System.Diagnostics;
using System.Text;

namespace CampusAutoLogin.Platform;

/// <summary>
/// Windows 移动热点（Mobile Hotspot）自动开启。
/// 需求：检测到有网络时自动开启热点，名称/密码沿用系统当前热点配置，不做修改。
///
/// v3.0.2：为了给自包含发行版瘦身，不再引用 WinRT 投影（Microsoft.Windows.SDK.NET.dll，约 23.7MB
/// 只为这一个功能）。改为调用系统自带的 Windows PowerShell 5.1 —— 它内置 WinRT 支持，
/// 在子进程里用 NetworkOperatorTetheringManager，语义与原来一致，不增加任何依赖/体积。
/// 全程 try/catch：不支持移动热点的机器（无网卡/驱动不支持/系统策略）记录日志并通知，
/// 绝不抛出、绝不影响主登录流程。
/// </summary>
public static class HotspotManager
{
    // Windows PowerShell 5.1 脚本（-EncodedCommand，UTF-16LE）。输出只用 ASCII 标记，避免控制台编码问题。
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        try {
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime]
            $null = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]
            $profile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
            if ($null -eq $profile) { Write-Output 'NOPROFILE'; exit 0 }
            $mgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($profile)
            $state = [string]$mgr.TetheringOperationalState
            Write-Output ('STATE=' + $state)
            if ($state -eq 'On') { exit 0 }
            $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
            $task = $asTask.MakeGenericMethod([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]).Invoke($null, @($mgr.StartTetheringAsync()))
            $result = $task.Result
            Write-Output ('RESULT=' + $result.Status)
            if ($result.AdditionalErrorMessage) { Write-Output ('MSG=' + $result.AdditionalErrorMessage) }
            exit 0
        } catch {
            Write-Output ('ERR=' + $_.Exception.Message)
            exit 1
        }
        """;

    /// <summary>
    /// 确保热点已开启（名称/密码沿用系统当前配置）。返回 true = 热点已开启（含本来就在线的情况）。
    /// </summary>
    public static async Task<bool> EnsureStartedAsync()
    {
        try
        {
            var (code, stdout, stderr) = await RunPowerShellAsync(Script);

            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (lines.Contains("NOPROFILE"))
            {
                Logger.Instance.Info("HOTSPOT 跳过：当前无互联网连接配置（未联网）");
                return false;
            }

            if (LineValue(lines, "STATE=") == "On")
            {
                Logger.Instance.Info("HOTSPOT 已处于开启状态");
                return true;
            }

            var result = LineValue(lines, "RESULT=");
            if (result == "Success")
            {
                Logger.Instance.Info("HOTSPOT 开启成功");
                return true;
            }

            if (result is not null)
            {
                Logger.Instance.Warn($"HOTSPOT 开启失败：Status={result}，{LineValue(lines, "MSG=")}");
                return false;
            }

            var err = LineValue(lines, "ERR=") ?? (stderr.Trim().Length > 0 ? stderr.Trim() : $"exit={code}");
            Logger.Instance.Warn("HOTSPOT 本机不支持或执行异常：" + err);
            return false;
        }
        catch (Exception ex)
        {
            // 机器不支持移动热点 / 权限不足 / 驱动问题：只记录，不抛出，不影响主登录流程
            Logger.Instance.Warn("HOTSPOT 本机不支持或执行异常：" + ex.Message);
            return false;
        }
    }

    private static string? LineValue(string[] lines, string prefix)
    {
        foreach (var l in lines)
            if (l.StartsWith(prefix, StringComparison.Ordinal))
                return l.Substring(prefix.Length).Trim();
        return null;
    }

    private static async Task<(int Code, string Out, string Err)> RunPowerShellAsync(string script)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(exe)) exe = "powershell.exe";

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 powershell.exe");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("powershell 超时");
        }
        return (p.ExitCode, await outTask, await errTask);
    }
}
