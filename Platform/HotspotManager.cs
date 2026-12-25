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
/// 热点开启失败时返回 false，供调度器按原间隔重试。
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
            if ($null -eq $profile) { exit 0 }
            $mgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($profile)
            $state = [string]$mgr.TetheringOperationalState
            Write-Output ('STATE=' + $state)
            if ($state -eq 'On') { exit 0 }
            $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
            $task = $asTask.MakeGenericMethod([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime]).Invoke($null, @($mgr.StartTetheringAsync()))
            $result = $task.Result
            Write-Output ('RESULT=' + $result.Status)
            exit 0
        } catch {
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
            var stdout = await RunPowerShellAsync(Script);
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Contains("STATE=On") || lines.Contains("RESULT=Success");
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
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
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 powershell.exe");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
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
        await errTask;
        return await outTask;
    }
}
