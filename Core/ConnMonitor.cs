namespace CampusAutoLogin.Core;

/// <summary>
/// 连通性探测 —— 唯一可靠的「是否已联网」判断。
/// 绝对不能只看 HTTP 200：Portal 劫持时会返回 200 + 一段门户 HTML。
/// 必须：generate_204 返回 204 且无 body；备用 msftconnecttest.txt body 严格等于期望值。
/// </summary>
public static class ConnMonitor
{
    private const string Url204 = "http://connect.rom.miui.com/generate_204";
    private const string UrlTxt = "http://www.msftconnecttest.com/connecttest.txt";
    private const string TxtExpect = "Microsoft Connect Test";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    { Timeout = TimeSpan.FromSeconds(3) };

    // ---- HTTPS「真外网」确认（v3.0.1）----
    // 校园网未认证时 AC 只能劫持 / 伪造 HTTP 应答（伪 204、门户 HTML 等）；
    // 对 HTTPS 无法伪造可信应答（证书校验失败 / 连接被重置 / 返回非目标内容）。
    // 用它来识破「连通性探测地址被放行 → 假在线」。
    private const string HttpsBaidu = "https://www.baidu.com/";
    private const string HttpsTxt = "https://www.msftconnecttest.com/connecttest.txt";

    private static readonly HttpClient Https = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>
    /// HTTPS 真外网确认：能拿到真实 HTTPS 应答（证书有效、内容符合预期）才算真联网。
    /// 普通 Portal 劫持伪造不了可信 HTTPS，一律返回 false（= 未联网 / 需重新认证）。
    /// </summary>
    public static async Task<bool> IsRealInternetAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Https.GetAsync(HttpsBaidu, ct);
            if (resp.IsSuccessStatusCode)
            {
                var html = await resp.Content.ReadAsStringAsync(ct);
                if (html.Contains("baidu", StringComparison.OrdinalIgnoreCase) ||
                    html.Contains("百度"))
                    return true;
            }
        }
        // 只有调用方真的取消才向上抛；HttpClient.Timeout 的 TaskCanceledException
        // 也是 OperationCanceledException —— 超时 = 「确认不了」→ 按未确认（false）处理，
        // 绝不能把它抛出去让调度循环停在重试里而走不到登录流程。
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* 证书校验失败 / 连接被重置等 → 未确认，换下一个 */ }

        try
        {
            using var resp = await Https.GetAsync(HttpsTxt, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
                return body == TxtExpect;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        return false;
    }

    public static async Task<bool> IsOnlineAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(Url204, ct);
            if ((int)resp.StatusCode == 204)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (body.Length == 0) return true;
            }
        }
        // v3.0.3：只有调用方真的取消（ct）才向上抛。HttpClient.Timeout 抛的 TaskCanceledException
        // 也是 OperationCanceledException —— 断网时探测地址整夜超时，若把它抛出去，调度循环会在
        // 「IsOnlineAsync 超时 → 退避 → 再超时」里打转，永远走不到 LoginAsync（12-16 夜间的日志）。
        // 超时只说明「探测不到」→ 换备用探测；都不行就 return false（= 未联网）→ 走登录流程。
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* 换备用探测 */ }

        try
        {
            using var resp = await Http.GetAsync(UrlTxt, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
                return body == TxtExpect;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        return false;
    }
}
